using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authorization;
using System.Diagnostics.CodeAnalysis;
using Fleans.Api.Authorization;
using Fleans.Application;
using Fleans.Application.DTOs;
using Fleans.Application.QueryModels;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Fleans.Api.Controllers
{
    // The caller's own work — tasks assigned or offered to them — is not limited by process: it needs
    // the global `user` role. A process operator (#1269) handles every task of their processes instead.
    [Authorize(Policy = FleansPolicies.RequireUserOfProcess)]
    [ApiController]
    [Route("[controller]")]
    public partial class UserTasksController : ControllerBase
    {
        private readonly ILogger<UserTasksController> _logger;
        private readonly IWorkflowCommandService _commandService;
        private readonly IWorkflowQueryService _workflowQueryService;
        private readonly IUserGroupResolver _userGroupResolver;
        private readonly IUserIdResolver _userIdResolver;
        private readonly ProcessAccess _access;

        public UserTasksController(
            ILogger<UserTasksController> logger,
            IWorkflowCommandService commandService,
            IWorkflowQueryService workflowQueryService,
            IUserGroupResolver userGroupResolver,
            IUserIdResolver userIdResolver,
            ProcessAccess access)
        {
            _access = access;
            _logger = logger;
            _commandService = commandService;
            _workflowQueryService = workflowQueryService;
            _userGroupResolver = userGroupResolver;
            _userIdResolver = userIdResolver;
        }

        [EnableRateLimiting("read")]
        [HttpGet(Name = "GetPendingTasks")]
        public async Task<IActionResult> GetPendingTasks(
            [FromQuery] string? assignee = null,
            [FromQuery] string? candidateGroup = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 20,
            [FromQuery] string? sorts = null,
            [FromQuery] string? filters = null)
        {
            // A caller without the operator role sees only their own work: tasks assigned or
            // offered to them, or offered to one of their groups. An operator of some processes sees
            // those processes' tasks, and their own work in any process when they ask for it: one
            // path per request, because an OR of the two would miss the task indexes (#1222).
            var scope = OperatorScope;
            if (scope.IsNone)
            {
                if (!TryResolveUserId(Guid.Empty, assignee, out var userId, out var rejection))
                    return rejection;

                if (candidateGroup is null)
                    assignee = userId;
                else if (!_userGroupResolver.Resolve(HttpContext, null).Contains(candidateGroup, StringComparer.Ordinal))
                    return Forbidden("candidateGroup must be one of the caller's groups");
                scope = ProcessScope.All;
            }
            else if (!scope.IsAll && UserScope.IsAll && IsOwnWork(assignee, candidateGroup))
            {
                scope = ProcessScope.All;
            }

            var request = new PageRequest(page, pageSize, sorts, filters);
            var result = await _workflowQueryService.GetPendingUserTasks(assignee, candidateGroup, request, scope);
            return Ok(result);
        }

        [EnableRateLimiting("read")]
        [HttpGet("{activityInstanceId:guid}", Name = "GetTask")]
        public async Task<IActionResult> GetTask(Guid activityInstanceId)
        {
            var scope = UserScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
                return TaskNotFound(scope, nameof(GetTask), activityInstanceId);

            if (!IsOperatorOf(task) && !CanSee(task))
                return TaskNotFound(scope, nameof(GetTask), activityInstanceId);

            return Ok(task);
        }

        [EnableRateLimiting("task-operation")]
        [HttpPost("{activityInstanceId:guid}/claim", Name = "ClaimTask")]
        public async Task<IActionResult> ClaimTask(Guid activityInstanceId, [FromBody] ClaimTaskRequest? request)
        {
            request ??= new ClaimTaskRequest(null);
            if (!TryResolveUserId(activityInstanceId, request.UserId, out var userId, out var rejection))
                return rejection;

            var scope = UserScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
                return TaskNotFound(scope, nameof(ClaimTask), activityInstanceId);

            try
            {
                var userGroups = _userGroupResolver.Resolve(HttpContext, request.UserGroups);
                LogUserTaskClaim(activityInstanceId, userId);
                await _commandService.ClaimUserTask(task.WorkflowInstanceId, activityInstanceId, userId, userGroups);
                return Ok();
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new ErrorResponse(ex.Message));
            }
        }

        [EnableRateLimiting("task-operation")]
        [HttpPost("{activityInstanceId:guid}/unclaim", Name = "UnclaimTask")]
        public async Task<IActionResult> UnclaimTask(Guid activityInstanceId)
        {
            var scope = UserScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
                return TaskNotFound(scope, nameof(UnclaimTask), activityInstanceId);

            if (!HoldsClaimOrIsOperator(task))
                return Forbidden("Only the user holding the claim or an operator can release this task");

            LogUserTaskUnclaim(activityInstanceId);
            await _commandService.UnclaimUserTask(task.WorkflowInstanceId, activityInstanceId);
            return Ok();
        }

        [EnableRateLimiting("task-operation")]
        [HttpPost("{activityInstanceId:guid}/complete", Name = "CompleteTask")]
        public async Task<IActionResult> CompleteTask(Guid activityInstanceId, [FromBody] CompleteTaskRequest? request)
        {
            if (!TryResolveUserId(activityInstanceId, request?.UserId, out var userId, out var rejection))
                return rejection;

            var scope = UserScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
                return TaskNotFound(scope, nameof(CompleteTask), activityInstanceId);

            var variables = VariableConverter.ToExpandoObject(request?.Variables);

            try
            {
                LogUserTaskComplete(activityInstanceId, userId);
                await _commandService.CompleteUserTask(
                    task.WorkflowInstanceId, activityInstanceId, userId, variables);
                return Ok();
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(new ErrorResponse(ex.Message));
            }
        }

        [EnableRateLimiting("task-operation")]
        [HttpPost("{activityInstanceId:guid}/fail", Name = "FailTask")]
        public async Task<IActionResult> FailTask(Guid activityInstanceId, [FromBody] FailTaskRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.ErrorMessage))
                return BadRequest(new ErrorResponse("ErrorMessage is required"));

            var scope = UserScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
            {
                if (await _workflowQueryService.UserTaskExists(activityInstanceId, scope))
                    return Ok();
                return TaskNotFound(scope, nameof(FailTask), activityInstanceId);
            }

            if (!HoldsClaimOrIsOperator(task))
                return Forbidden("Only the user holding the claim or an operator can fail this task");

            LogUserTaskFail(activityInstanceId, request.ErrorCode);
            await _commandService.FailUserTask(
                task.WorkflowInstanceId, activityInstanceId, request.ErrorCode, request.ErrorMessage);
            return Ok();
        }

        [Authorize(Policy = FleansPolicies.RequireOperatorOfProcess)]
        [EnableRateLimiting("task-operation")]
        [HttpPost("{activityInstanceId:guid}/cancel", Name = "CancelTask")]
        public async Task<IActionResult> CancelTask(Guid activityInstanceId, [FromBody] CancelTaskRequest? request)
        {
            var scope = OperatorScope;
            var task = await _workflowQueryService.GetUserTask(activityInstanceId, scope);
            if (task == null)
            {
                if (await _workflowQueryService.UserTaskExists(activityInstanceId, scope))
                    return Ok();
                return TaskNotFound(scope, nameof(CancelTask), activityInstanceId);
            }

            LogUserTaskCancel(activityInstanceId);
            await _commandService.CancelUserTask(task.WorkflowInstanceId, activityInstanceId, request?.Reason);
            return Ok();
        }

        // With authentication off every policy allows everyone, so nothing below restricts a caller.
        private ProcessScope OperatorScope => _access.ScopeOf(User, FleansPolicies.RequireOperator);

        /// <summary>All processes with the global <c>user</c> role, else those the caller is an operator of.</summary>
        private ProcessScope UserScope => _access.ScopeOf(User, FleansPolicies.RequireUser);

        private bool IsOperatorOf(UserTaskResponse task) => OperatorScope.Contains(task.ProcessDefinitionKey);

        // A task of another process answers as an unknown id does.
        private IActionResult TaskNotFound(ProcessScope scope, string operation, Guid activityInstanceId) =>
            this.NotFoundIn(_access, scope, operation, activityInstanceId, $"User task '{activityInstanceId}' not found");

        private bool IsOwnWork(string? assignee, string? candidateGroup)
        {
            if (assignee is null)
                return candidateGroup is not null
                    && _userGroupResolver.Resolve(HttpContext, null).Contains(candidateGroup, StringComparer.Ordinal);

            var caller = _userIdResolver.Resolve(HttpContext, null);
            return caller.Status == UserIdResolutionStatus.Resolved
                && string.Equals(assignee, caller.UserId, StringComparison.Ordinal);
        }

        private bool HoldsClaimOrIsOperator(UserTaskResponse task)
        {
            if (IsOperatorOf(task))
                return true;

            var caller = _userIdResolver.Resolve(HttpContext, null);
            var allowed = caller.Status == UserIdResolutionStatus.Resolved
                && string.Equals(task.ClaimedBy, caller.UserId, StringComparison.Ordinal);
            if (!allowed)
                LogUserTaskNotClaimHolder(task.ActivityInstanceId);
            return allowed;
        }

        // The claim rule (assignee / candidate user / candidate group, or no constraint at all),
        // plus the user who already holds the claim.
        private bool CanSee(UserTaskResponse task)
        {
            var caller = _userIdResolver.Resolve(HttpContext, null);
            if (caller.Status != UserIdResolutionStatus.Resolved)
                return false;

            var userId = caller.UserId;
            if (task.Assignee is null && task.CandidateUsers.Count == 0 && task.CandidateGroups.Count == 0)
                return true;
            if (task.Assignee == userId || task.ClaimedBy == userId || task.CandidateUsers.Contains(userId))
                return true;

            var groups = _userGroupResolver.Resolve(HttpContext, null);
            return groups.Any(g => task.CandidateGroups.Contains(g, StringComparer.Ordinal));
        }

        private ObjectResult Forbidden(string message) =>
            StatusCode(StatusCodes.Status403Forbidden, new ErrorResponse(message));

        /// <summary>
        /// Resolves the acting user via <see cref="IUserIdResolver"/> (#793). Under JWT the
        /// token is authoritative and a differing body <c>UserId</c> is a 403. Rejection
        /// messages stay identifier-free.
        /// </summary>
        private bool TryResolveUserId(
            Guid activityInstanceId,
            string? bodyUserId,
            out string userId,
            [NotNullWhen(false)] out IActionResult? rejection)
        {
            var resolution = _userIdResolver.Resolve(HttpContext, bodyUserId);
            userId = resolution.UserId ?? string.Empty;
            switch (resolution.Status)
            {
                case UserIdResolutionStatus.Resolved:
                    rejection = null;
                    return true;
                case UserIdResolutionStatus.Mismatch:
                    LogUserTaskUserIdMismatch(activityInstanceId);
                    rejection = StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse("UserId does not match the authenticated user"));
                    return false;
                case UserIdResolutionStatus.NoIdentityClaim:
                    LogUserTaskNoIdentityClaim(activityInstanceId);
                    rejection = StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse("Authenticated user has no user id claim"));
                    return false;
                default:
                    rejection = BadRequest(new ErrorResponse("UserId is required"));
                    return false;
            }
        }

        [LoggerMessage(EventId = 8004, Level = LogLevel.Information,
            Message = "Claiming user task {ActivityInstanceId} for user {UserId}")]
        private partial void LogUserTaskClaim(Guid activityInstanceId, string userId);

        [LoggerMessage(EventId = 8005, Level = LogLevel.Information,
            Message = "Unclaiming user task {ActivityInstanceId}")]
        private partial void LogUserTaskUnclaim(Guid activityInstanceId);

        [LoggerMessage(EventId = 8006, Level = LogLevel.Information,
            Message = "Completing user task {ActivityInstanceId} by user {UserId}")]
        private partial void LogUserTaskComplete(Guid activityInstanceId, string userId);

        [LoggerMessage(EventId = 8007, Level = LogLevel.Information,
            Message = "Failing user task {ActivityInstanceId} with error code {ErrorCode}")]
        private partial void LogUserTaskFail(Guid activityInstanceId, string errorCode);

        [LoggerMessage(EventId = 8008, Level = LogLevel.Information,
            Message = "Cancelling user task {ActivityInstanceId}")]
        private partial void LogUserTaskCancel(Guid activityInstanceId);

        [LoggerMessage(EventId = 8009, Level = LogLevel.Warning,
            Message = "Rejected user task operation on {ActivityInstanceId}: body UserId does not match the authenticated user")]
        private partial void LogUserTaskUserIdMismatch(Guid activityInstanceId);

        [LoggerMessage(EventId = 8010, Level = LogLevel.Warning,
            Message = "Rejected user task operation on {ActivityInstanceId}: authenticated principal has no user id claim (check Authentication:UserIdClaim)")]
        private partial void LogUserTaskNoIdentityClaim(Guid activityInstanceId);

        [LoggerMessage(EventId = 8014, Level = LogLevel.Warning,
            Message = "Rejected user task operation on {ActivityInstanceId}: the caller does not hold the claim and is not an operator")]
        private partial void LogUserTaskNotClaimHolder(Guid activityInstanceId);
    }
}
