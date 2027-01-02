using System.Dynamic;
using Fleans.Application;
using Fleans.Application.DTOs;
using Fleans.Application.Grains;
using Fleans.Application.QueryModels;
using Fleans.Domain;
using Fleans.Domain.Events;
using Fleans.Domain.Sequences;
using Fleans.Domain.States;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Sieve.Models;
using Sieve.Services;

namespace Fleans.Persistence;

public class WorkflowQueryService : IWorkflowQueryService
{
    // CQRS carve-out (see #661): field type stays IDbContextFactory<FleanQueryDbContext>
    // rather than IFleanQueryContextFactory because the body delegates to
    // _userTaskFilter.GetFilteredBase(db, ...) which by contract takes the concrete
    // FleanQueryDbContext (PostgresUserTaskFilterStrategy needs DbSet<T> for FromSqlInterpolated).
    private readonly IDbContextFactory<FleanQueryDbContext> _dbContextFactory;
    private readonly ISieveProcessor _sieveProcessor;
    private readonly IUserTaskFilterStrategy _userTaskFilter;
    private readonly IGrainFactory _grainFactory;
    private readonly IEventStore _eventStore;

    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        TypeNameHandling = TypeNameHandling.Auto,
        PreserveReferencesHandling = PreserveReferencesHandling.Objects,
        SerializationBinder = new DomainAssemblySerializationBinder()
    };

    public WorkflowQueryService(
        IDbContextFactory<FleanQueryDbContext> dbContextFactory,
        ISieveProcessor sieveProcessor,
        IUserTaskFilterStrategy userTaskFilter,
        IGrainFactory grainFactory,
        IEventStore eventStore)
    {
        _dbContextFactory = dbContextFactory;
        _sieveProcessor = sieveProcessor;
        _userTaskFilter = userTaskFilter;
        _grainFactory = grainFactory;
        _eventStore = eventStore;
    }

    public async Task<bool> IsInstanceInScope(Guid workflowInstanceId, ProcessScope scope)
    {
        if (scope.IsAll)
            return true;
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return IsInScope(await ProcessDefinitionIdOf(db, workflowInstanceId), scope);
    }

    private static bool IsInScope(string? processDefinitionId, ProcessScope scope) =>
        scope.IsAll
        || (processDefinitionId is not null && scope.Contains(ProcessDefinition.ExtractKeyFromId(processDefinitionId)));

    // The row may not be projected yet (#861); the grain knows its definition.
    private async Task<string?> ProcessDefinitionIdOf(FleanQueryDbContext db, Guid instanceId) =>
        await db.WorkflowInstances
            .Where(w => w.Id == instanceId)
            .Select(w => w.ProcessDefinitionId)
            .FirstOrDefaultAsync()
        ?? (await _grainFactory.GetGrain<IWorkflowInstanceGrain>(instanceId).GetStateSnapshot())?.ProcessDefinitionId;

    public async Task<InstanceStateSnapshot?> GetStateSnapshot(Guid workflowInstanceId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        // A running instance projects only its row — its details come from the grain. A completed
        // one has them in the read model, so viewing it does not activate (and replay) the grain.
        // The projector runs behind the journal (#861): no row yet, or a row that does not say
        // completed yet, is answered by the grain too, so a caller sees its own writes.
        // Tracked, so a completed instance's details can be loaded onto it below.
        var state = await db.WorkflowInstances.AsTracking().FirstOrDefaultAsync(s => s.Id == workflowInstanceId);
        if (state is null || !state.IsCompleted)
        {
            var live = await _grainFactory.GetGrain<IWorkflowInstanceGrain>(workflowInstanceId).GetStateSnapshot();
            // An id that was never started has no creation time: not found.
            if (live?.CreatedAt is null || !IsInScope(live.ProcessDefinitionId, scope))
                return null;
            if (!live.HistoryPruned)
                return live;

            // The grain pruned finished entries from its state (#1050): the whole history is in
            // the journal, replayed here so that it never holds up the instance's turns.
            return await InstanceStateSnapshots.FromJournalAsync(_eventStore, workflowInstanceId,
                await LoadWorkflowDefinition(db, live.ProcessDefinitionId));
        }

        if (!IsInScope(state.ProcessDefinitionId, scope))
            return null;

        var entry = db.Entry(state);
        await entry.Collection(s => s.Entries).LoadAsync();
        await entry.Collection(s => s.VariableStates).LoadAsync();
        await entry.Collection(s => s.ConditionSequenceStates).LoadAsync();

        var workflowDef = await LoadWorkflowDefinition(db, state.ProcessDefinitionId);
        var projectedVersion = entry.Property<int>(FleanModelConfiguration.ProjectedVersion).CurrentValue;
        return InstanceStateSnapshots.From(state, workflowDef, projectedVersion, isFromReadModel: true);
    }

    /// <summary>The process definition, for condition enrichment.</summary>
    private static async Task<WorkflowDefinition?> LoadWorkflowDefinition(FleanQueryDbContext db, string? processDefinitionId)
    {
        if (processDefinitionId is null)
            return null;

        // The workflow column only: the BPMN XML is not needed here.
        return await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionId == processDefinitionId)
            .Select(p => p.Workflow)
            .FirstOrDefaultAsync();
    }

    public async Task<int> GetMaxVersionByKeyAsync(string processDefinitionKey, ProcessScope scope)
    {
        if (!scope.Contains(processDefinitionKey))
            return 0;
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        return await db.ProcessDefinitions
            .Where(d => d.ProcessDefinitionKey == processDefinitionKey)
            .Select(d => (int?)d.Version)
            .MaxAsync() ?? 0;
    }

    public async Task<PagedResult<ProcessDefinitionSummary>> GetAllProcessDefinitions(PageRequest page, ProcessScope scope)
    {
        page = page.Normalize();
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var sieveModel = new SieveModel
        {
            Sorts = page.Sorts,
            Filters = page.Filters,
            Page = page.Page,
            PageSize = page.PageSize
        };

        var baseQuery = db.ProcessDefinitions.InScope(scope, d => d.ProcessDefinitionKey);
        var filteredQuery = _sieveProcessor.Apply(sieveModel, baseQuery, applyPagination: false);
        var totalCount = await filteredQuery.CountAsync();

        var items = await ProjectToSummary(filteredQuery
            .Skip((page.Page - 1) * page.PageSize)
            .Take(page.PageSize))
            .ToListAsync();

        return new PagedResult<ProcessDefinitionSummary>(
            items, totalCount, page.Page, page.PageSize);
    }

    public async Task<PagedResult<ProcessDefinitionGroup>> GetProcessDefinitionGroups(PageRequest page, ProcessScope scope)
    {
        page = page.Normalize();
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        // Step 1: Apply Sieve filtering only (no sort, no pagination)
        var sieveModel = new SieveModel
        {
            Filters = page.Filters
        };
        var filteredQuery = _sieveProcessor.Apply(sieveModel, db.ProcessDefinitions.InScope(scope, d => d.ProcessDefinitionKey),
            applyPagination: false, applySorting: false);

        // Step 2: Get distinct keys with explicit group-level ordering
        var groupedKeys = filteredQuery
            .GroupBy(d => d.ProcessDefinitionKey);

        // Step 3: Apply sort at group level
        var sortField = page.Sorts?.TrimStart('-');
        var descending = page.Sorts?.StartsWith('-') == true;

        // Count before ordering to avoid unnecessary ORDER BY in COUNT query
        var totalCount = await groupedKeys.Select(g => g.Key).CountAsync();

        IQueryable<string> orderedKeys = sortField switch
        {
            "DeployedAt" => descending
                ? groupedKeys.OrderByDescending(g => g.Max(d => d.DeployedAt)).Select(g => g.Key)
                : groupedKeys.OrderBy(g => g.Max(d => d.DeployedAt)).Select(g => g.Key),
            _ => descending
                ? groupedKeys.OrderByDescending(g => g.Key).Select(g => g.Key)
                : groupedKeys.OrderBy(g => g.Key).Select(g => g.Key)
        };

        // Step 4: Paginate keys
        var pagedKeys = await orderedKeys
            .Skip((page.Page - 1) * page.PageSize)
            .Take(page.PageSize)
            .ToListAsync();

        // Step 5: Fetch ALL versions for the paged keys (intentionally unfiltered).
        // When a filter like IsActive==true narrows which keys appear, we still
        // show every version within those keys for management purposes.
        var definitions = await ProjectToSummary(db.ProcessDefinitions
            .Where(d => pagedKeys.Contains(d.ProcessDefinitionKey))
            .OrderBy(d => d.ProcessDefinitionKey)
            .ThenByDescending(d => d.Version))
            .ToListAsync();

        // Step 6: Build groups (preserve page order)
        var defsByKey = definitions.GroupBy(d => d.ProcessDefinitionKey)
            .ToDictionary(g => g.Key, g => g.ToList());

        var groups = pagedKeys
            .Where(key => defsByKey.ContainsKey(key))
            .Select(key => new ProcessDefinitionGroup(key, defsByKey[key]))
            .ToList();

        return new PagedResult<ProcessDefinitionGroup>(
            groups, totalCount, page.Page, page.PageSize);
    }

    // Only the columns a summary shows: the counts are stored at deploy (#1224), so neither the
    // BPMN XML nor the serialized workflow is read or deserialized for a list.
    private static IQueryable<ProcessDefinitionSummary> ProjectToSummary(IQueryable<ProcessDefinition> query) =>
        query.Select(d => new ProcessDefinitionSummary(
            d.ProcessDefinitionId, d.ProcessDefinitionKey, d.Version, d.DeployedAt,
            EF.Property<int>(d, FleanModelConfiguration.ActivityCount),
            EF.Property<int>(d, FleanModelConfiguration.SequenceFlowCount),
            d.IsActive, null, false));

    public async Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKey(
        string processDefinitionKey, PageRequest page, ProcessScope scope, string? businessId = null)
    {
        page = page.Normalize();
        if (!scope.Contains(processDefinitionKey))
            return new PagedResult<WorkflowInstanceInfo>([], 0, page.Page, page.PageSize);
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var definitionIds = await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionKey == processDefinitionKey)
            .Select(p => p.ProcessDefinitionId)
            .ToListAsync();
        var baseQuery = InstancesOf(db.WorkflowInstances, definitionIds);

        return await ApplySieveAndProject(baseQuery, page, businessId);
    }

    public async Task<PagedResult<WorkflowInstanceInfo>> GetInstancesByKeyAndVersion(
        string key, int version, PageRequest page, ProcessScope scope, string? businessId = null)
    {
        page = page.Normalize();
        if (!scope.Contains(key))
            return new PagedResult<WorkflowInstanceInfo>([], 0, page.Page, page.PageSize);
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var definitionIds = await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionKey == key && p.Version == version)
            .Select(p => p.ProcessDefinitionId)
            .ToListAsync();
        var baseQuery = InstancesOf(db.WorkflowInstances, definitionIds);

        return await ApplySieveAndProject(baseQuery, page, businessId);
    }

    /// <summary>
    /// The instances of the given definition versions. The ids are resolved first rather than joined
    /// in SQL: with one version the filter is an equality, so the newest-first page and the capped
    /// count read <c>(ProcessDefinitionId, CreatedAt DESC, Id)</c> in order. A semi-join or
    /// <c>= ANY</c> over several versions still sorts every instance of the key (#1257).
    /// </summary>
    internal static IQueryable<WorkflowInstanceState> InstancesOf(
        IQueryable<WorkflowInstanceState> instances, IReadOnlyList<string> definitionIds)
    {
        if (definitionIds.Count == 1)
        {
            var id = definitionIds[0];
            return instances.Where(w => w.ProcessDefinitionId == id);
        }

        return instances.Where(w => w.ProcessDefinitionId != null && definitionIds.Contains(w.ProcessDefinitionId));
    }

    /// <summary>The default list order, newest first; <c>Id</c> makes it total. The index serves it as is.</summary>
    internal static IOrderedQueryable<WorkflowInstanceState> NewestFirst(IQueryable<WorkflowInstanceState> query) =>
        query.OrderByDescending(w => w.CreatedAt).ThenBy(w => w.Id);

    /// <summary>Instance lists count at most this many matches past the requested page (#1223).</summary>
    public const int InstanceCountCap = 10_000;

    private async Task<PagedResult<WorkflowInstanceInfo>> ApplySieveAndProject(
        IQueryable<WorkflowInstanceState> baseQuery, PageRequest page, string? businessId)
    {
        // Same rules as at start: a blank or over-long filter is a bad request (400), not "no match".
        BusinessIdRules.Validate(businessId);
        if (businessId is not null)
            baseQuery = baseQuery.Where(w => w.BusinessId == businessId);

        var sieveModel = new SieveModel
        {
            Sorts = page.Sorts,
            Filters = page.Filters,
            Page = page.Page,
            PageSize = page.PageSize
        };

        // An exact COUNT(*) reads every matching instance on every page (#1223). Count one past
        // the cap instead: the cap is at least the end of the requested page, so the caller always
        // knows whether a next page exists, and a capped count is reported as "at least".
        // The count has no ORDER BY, so its LIMIT stops after that many rows whatever the sort.
        var countQuery = _sieveProcessor.Apply(sieveModel, baseQuery, applySorting: false, applyPagination: false);
        var countLimit = (int)Math.Min(int.MaxValue - 1, Math.Max(InstanceCountCap, (long)page.Page * page.PageSize));
        var totalCount = await countQuery.Take(countLimit + 1).CountAsync();
        var isCapped = totalCount > countLimit;

        // With no sort the pages had no ORDER BY, so rows could repeat or go missing across pages.
        // Default to newest first, the order the (ProcessDefinitionId, CreatedAt DESC, Id) index serves.
        var filteredQuery = string.IsNullOrWhiteSpace(page.Sorts)
            ? NewestFirst(countQuery)
            : _sieveProcessor.Apply(sieveModel, baseQuery, applyPagination: false);

        // Apply pagination manually on the already-filtered-and-sorted query
        var pagedQuery = filteredQuery
            .Skip((page.Page - 1) * page.PageSize)
            .Take(page.PageSize);

        var items = await pagedQuery.Select(w => new WorkflowInstanceInfo(
            w.Id, w.ProcessDefinitionId ?? "", w.IsStarted, w.IsCompleted, w.IsCancelled, w.IsFailed,
            w.CreatedAt, w.ExecutionStartedAt, w.CompletedAt, w.BusinessId,
            EF.Property<int>(w, FleanModelConfiguration.ProjectedVersion))).ToListAsync();

        return new PagedResult<WorkflowInstanceInfo>(
            items, totalCount, page.Page, page.PageSize, isCapped);
    }

    public async Task<string?> GetBpmnXml(Guid instanceId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var processDefinitionId = await ProcessDefinitionIdOf(db, instanceId);
        if (processDefinitionId is null || !IsInScope(processDefinitionId, scope))
            return null;

        return await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionId == processDefinitionId)
            .Select(p => p.BpmnXml)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetBpmnXmlByKey(string processDefinitionKey, ProcessScope scope)
    {
        if (!scope.Contains(processDefinitionKey))
            return null;
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        return await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionKey == processDefinitionKey)
            .OrderByDescending(p => p.Version)
            .Select(p => p.BpmnXml)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetBpmnXmlByKeyAndVersion(string key, int version, ProcessScope scope)
    {
        if (!scope.Contains(key))
            return null;
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        return await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionKey == key && p.Version == version)
            .Select(p => p.BpmnXml)
            .FirstOrDefaultAsync();
    }

    public async Task<string?> GetProcessDefinitionId(string key, int version, ProcessScope scope)
    {
        if (!scope.Contains(key))
            return null;
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        return await db.ProcessDefinitions
            .Where(p => p.ProcessDefinitionKey == key && p.Version == version)
            .Select(p => p.ProcessDefinitionId)
            .FirstOrDefaultAsync();
    }

    public async Task<IReadOnlyList<Guid>> GetRunningInstanceIds(string processDefinitionId, Guid? afterId, int limit, ProcessScope scope)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (!IsInScope(processDefinitionId, scope))
            return [];
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var query = RunningInstances(db, processDefinitionId);
        if (afterId is { } after)
            query = query.Where(w => w.Id.CompareTo(after) > 0);

        return await query.OrderBy(w => w.Id).Select(w => w.Id).Take(limit).ToListAsync();
    }

    public async Task<int> CountRunningInstances(string processDefinitionId, ProcessScope scope)
    {
        if (!IsInScope(processDefinitionId, scope))
            return 0;
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return await RunningInstances(db, processDefinitionId).CountAsync();
    }

    private static IQueryable<WorkflowInstanceState> RunningInstances(FleanQueryDbContext db, string processDefinitionId)
        => db.WorkflowInstances.Where(w => w.ProcessDefinitionId == processDefinitionId && w.IsStarted && !w.IsCompleted);

    public async Task<PagedResult<UserTaskResponse>> GetPendingUserTasks(
        string? assignee, string? candidateGroup, PageRequest page, ProcessScope scope)
    {
        page = page.Normalize();
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        // Layer 1: provider-specific base query. PG injects array containment conditions via
        // raw SQL (FromSqlInterpolated); SQLite returns a plain AsQueryable() and relies on
        // the in-memory filter path below. See IUserTaskFilterStrategy / #415.
        // "Pending" excludes terminal tasks. Completed / failed / cancelled tasks keep their
        // final state (CompleteUserTaskPersistenceEffect) and are retained for audit — they
        // must not surface here (matches GetUserTask).
        // Composes on top of the PG FromSqlInterpolated base as a WHERE clause.
        var baseQuery = _userTaskFilter.GetFilteredBase(db, assignee, candidateGroup)
            .Where(t => (t.TaskState == UserTaskLifecycleState.Created || t.TaskState == UserTaskLifecycleState.Claimed))
            .InScope(scope, t => t.ProcessDefinitionKey);

        // Layer 2: Sieve for sort + any caller-supplied filters (e.g. TaskState).
        var sieveModel = new SieveModel
        {
            Sorts = page.Sorts ?? "-CreatedAt",
            Filters = page.Filters
        };
        var sievedQuery = _sieveProcessor.Apply(sieveModel, baseQuery, applyPagination: false);

        if (_userTaskFilter.PushesToSql)
        {
            // PG path: filter, count, and pagination all push to SQL.
            // The silo materializes only PageSize rows regardless of total matching count.
            var totalCount = await sievedQuery.CountAsync();
            var items = (await sievedQuery
                    .Skip((page.Page - 1) * page.PageSize)
                    .Take(page.PageSize)
                    .ToListAsync())
                .Select(ToUserTaskDto)
                .ToList();

            return new PagedResult<UserTaskResponse>(
                items, totalCount, page.Page, page.PageSize);
        }
        else
        {
            // SQLite path: materialize, then filter and paginate in memory.
            // Existing behavior preserved when no SQL pushdown is available.
            var tasks = await sievedQuery.ToListAsync();
            var filteredList = ApplyUserTaskFilters(tasks, assignee, candidateGroup).ToList();
            var totalCount = filteredList.Count;
            var items = filteredList
                .Skip((page.Page - 1) * page.PageSize)
                .Take(page.PageSize)
                .Select(ToUserTaskDto)
                .ToList();

            return new PagedResult<UserTaskResponse>(
                items, totalCount, page.Page, page.PageSize);
        }
    }

    private static IEnumerable<UserTaskState> ApplyUserTaskFilters(
        IEnumerable<UserTaskState> tasks, string? assignee, string? candidateGroup)
    {
        if (assignee is not null)
        {
            tasks = tasks.Where(t =>
                t.Assignee == assignee ||
                t.ClaimedBy == assignee ||
                t.CandidateUsers.Contains(assignee));
        }

        if (candidateGroup is not null)
        {
            tasks = tasks.Where(t => t.CandidateGroups.Contains(candidateGroup));
        }

        return tasks;
    }

    public async Task<UserTaskResponse?> GetUserTask(Guid activityInstanceId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        // Completed tasks are retained in storage for audit/history but are not
        // returned from active-task lookups — callers receive null (→ 404).
        var task = await db.UserTasks
            .InScope(scope, t => t.ProcessDefinitionKey)
            .FirstOrDefaultAsync(t => t.ActivityInstanceId == activityInstanceId
                && (t.TaskState == UserTaskLifecycleState.Created || t.TaskState == UserTaskLifecycleState.Claimed));

        return task is null ? null : ToUserTaskDto(task);
    }

    public async Task<bool> UserTaskExists(Guid activityInstanceId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return await db.UserTasks.InScope(scope, t => t.ProcessDefinitionKey).AnyAsync(t => t.ActivityInstanceId == activityInstanceId);
    }

    public async Task<IReadOnlyList<UserTaskState>> GetActiveUserTasksForWorkflow(Guid workflowInstanceId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        return await db.UserTasks
            .InScope(scope, t => t.ProcessDefinitionKey)
            .Where(t => t.WorkflowInstanceId == workflowInstanceId
                        && (t.TaskState == UserTaskLifecycleState.Created || t.TaskState == UserTaskLifecycleState.Claimed))
            .ToListAsync();
    }

    private static UserTaskResponse ToUserTaskDto(UserTaskState t) =>
        new(t.WorkflowInstanceId, t.ActivityInstanceId, t.ActivityId,
            t.Assignee, t.CandidateGroups, t.CandidateUsers,
            t.ClaimedBy, t.TaskState.ToString(), t.CreatedAt,
            t.ExpectedOutputVariables, t.ProcessDefinitionKey);

    public async Task<IReadOnlyList<DeploymentRequestSummary>> GetDeploymentRequests(
        ProcessScope scope, DeploymentRequestStatus? status = null, int limit = 100)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var query = db.DeploymentRequests.InScope(scope, r => r.ProcessDefinitionKey);
        if (status is { } s)
            query = query.Where(r => r.Status == s);

        return await query
            .OrderByDescending(r => r.RequestedAt)
            .Take(limit)
            .Select(r => new DeploymentRequestSummary(
                r.Id, r.ProcessDefinitionKey, r.RequestedBy, r.RequestedAt, r.Comment,
                r.RequiredApprovals, r.Approvals, r.Status, r.DeployDisabled,
                r.ClosedBy, r.CloseReason, r.DeployedVersion, r.DeployError, r.ReviewerGroups))
            .ToListAsync();
    }

    public async Task<IReadOnlyList<ProcessVersionFingerprint>> GetVersionFingerprints(
        IReadOnlyCollection<string> processDefinitionKeys, bool latestOnly, ProcessScope scope)
    {
        if (!scope.IsAll)
            processDefinitionKeys = processDefinitionKeys.Where(scope.Contains).ToList();
        if (processDefinitionKeys.Count == 0)
            return [];
        await using var db = await _dbContextFactory.CreateDbContextAsync();

        var query = db.ProcessDefinitions.Where(d => processDefinitionKeys.Contains(d.ProcessDefinitionKey));
        if (latestOnly)
            query = query.Where(d => d.Version == db.ProcessDefinitions
                .Where(o => o.ProcessDefinitionKey == d.ProcessDefinitionKey)
                .Max(o => o.Version));

        // The hash is stored at deploy (#1224): neither the XML nor the workflow column is read.
        var rows = await query
            .Select(d => new ProcessVersionFingerprint(d.ProcessDefinitionKey, d.Version, d.IsActive, d.DeployedAt,
                EF.Property<string>(d, FleanModelConfiguration.BpmnSha256)))
            .ToListAsync();

        return rows
            .OrderBy(r => r.ProcessDefinitionKey, StringComparer.Ordinal)
            .ThenByDescending(r => r.Version)
            .ToList();
    }

    public async Task<DeploymentRequestState?> GetDeploymentRequest(Guid requestId, ProcessScope scope)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return await db.DeploymentRequests.InScope(scope, r => r.ProcessDefinitionKey).FirstOrDefaultAsync(r => r.Id == requestId);
    }

    public async Task<DeploymentRequestState?> FindOpenDeploymentRequest(string bpmnXml, bool deployDisabled)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        // Open requests are few, so the XML comparison only runs on a handful of rows. Only Pending
        // counts: an Approved request is one whose deploy failed, and a resubmit should try again.
        return await db.DeploymentRequests
            .Where(r => r.Status == DeploymentRequestStatus.Pending
                && r.DeployDisabled == deployDisabled
                && r.BpmnXml == bpmnXml)
            .OrderBy(r => r.RequestedAt)
            .FirstOrDefaultAsync();
    }

    // Registered events (#754). The subscription tables grow with every instance parked on a
    // catch event, so each section is read one page at a time, ordered by the table's key.
    // The query context exposes the registration/subscription tables with NoTracking.

    public async Task<PagedResult<MessageStartEventRow>> GetMessageStartEvents(
        PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        var query = db.MessageStartEventRegistrations.AsNoTracking()
            .InScope(scope, r => r.ProcessDefinitionKey);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(r => r.MessageName.Contains(search) || r.ProcessDefinitionKey.Contains(search));

        return await ToPagedResultAsync(
            query.OrderBy(r => r.MessageName).ThenBy(r => r.ProcessDefinitionKey)
                .Select(r => new MessageStartEventRow(r.MessageName, r.ProcessDefinitionKey)),
            page, ct);
    }

    public async Task<PagedResult<SignalStartEventRow>> GetSignalStartEvents(
        PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        var query = db.SignalStartEventRegistrations.AsNoTracking()
            .InScope(scope, r => r.ProcessDefinitionKey);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(r => r.SignalName.Contains(search) || r.ProcessDefinitionKey.Contains(search));

        return await ToPagedResultAsync(
            query.OrderBy(r => r.SignalName).ThenBy(r => r.ProcessDefinitionKey)
                .Select(r => new SignalStartEventRow(r.SignalName, r.ProcessDefinitionKey)),
            page, ct);
    }

    public async Task<PagedResult<ConditionalStartEventRow>> GetConditionalStartEvents(
        PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        // A listener row may persist with IsRegistered=false after un-deploy, before the row is deleted.
        var query = db.ConditionalStartEventListeners.AsNoTracking().Where(l => l.IsRegistered)
            .InScope(scope, l => l.ProcessDefinitionKey);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(l => l.ProcessDefinitionKey.Contains(search));

        return await ToPagedResultAsync(
            query.OrderBy(l => l.Key)
                .Select(l => new ConditionalStartEventRow(l.ProcessDefinitionKey, l.ActivityId, l.ConditionExpression)),
            page, ct);
    }

    public async Task<PagedResult<MessageSubscriptionRow>> GetActiveMessageSubscriptions(
        PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        // Delete-on-completion: every row present is an active subscription. MessageName is the
        // row key — the "name/escaped-key" composite — so search also matches the escaped key.
        var query = db.MessageSubscriptions.AsNoTracking()
            .InScope(scope, s => s.ProcessDefinitionKey);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(s => s.MessageName.Contains(search));

        var result = await ToPagedResultAsync(
            query.OrderBy(s => s.MessageName)
                .Select(s => new MessageSubscriptionRow(
                    s.MessageName, s.CorrelationKey, s.WorkflowInstanceId, s.ActivityId, s.HostActivityInstanceId,
                    "", s.BusinessId)),
            page, ct);
        // Show the name part of the composite key; keep the escaped value part for a send (#1238).
        return result with
        {
            Items = result.Items
                .Select(row => row with
                {
                    MessageName = MessageCorrelationKey.MessageNameOf(row.MessageName),
                    CorrelationValue = MessageCorrelationKey.ValueOf(row.MessageName)
                })
                .ToList()
        };
    }

    public async Task<PagedResult<SignalSubscriptionRow>> GetActiveSignalSubscriptions(
        PageRequest page, ProcessScope scope, string? search = null, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        // Delete-on-completion: every row present is an active subscription.
        var query = db.SignalSubscriptions.AsNoTracking()
            .InScope(scope, s => s.ProcessDefinitionKey);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(s => s.SignalName.Contains(search));

        return await ToPagedResultAsync(
            query.OrderBy(s => s.SignalName).ThenBy(s => s.Bucket)
                .ThenBy(s => s.WorkflowInstanceId).ThenBy(s => s.ActivityId)
                .Select(s => new SignalSubscriptionRow(
                    s.SignalName, s.WorkflowInstanceId, s.ActivityId, s.HostActivityInstanceId)),
            page, ct);
    }

    private static async Task<PagedResult<T>> ToPagedResultAsync<T>(
        IQueryable<T> ordered, PageRequest page, CancellationToken ct)
    {
        page = page.Normalize();
        var totalCount = await ordered.CountAsync(ct);
        var items = await ordered
            .Skip((page.Page - 1) * page.PageSize)
            .Take(page.PageSize)
            .ToListAsync(ct);
        return new PagedResult<T>(items, totalCount, page.Page, page.PageSize);
    }
}
