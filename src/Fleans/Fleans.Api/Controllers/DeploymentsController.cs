using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authorization;
using System.Diagnostics.CodeAnalysis;
using Fleans.Api.Authorization;
using Fleans.Application;
using Fleans.Application.QueryModels;
using Fleans.Domain.States;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Fleans.Api.Controllers
{
    /// <summary>
    /// Deployment requests (#900): a deploy that needs <c>Fleans:Deployments:RequiredApprovals</c>
    /// approvals from distinct reviewers, never the requester. With 0 required, submitting deploys
    /// at once — which is how another environment's Admin UI promotes a version here. Rule
    /// violations surface through <see cref="GlobalExceptionHandler"/>: 400 bad input, 404 unknown
    /// request, 409 a transition the request's status or the four-eyes rule forbids.
    /// </summary>
    // Per-action policies: a deployer may deploy without holding operator (stacked attributes AND).
    [ApiController]
    [Route("[controller]")]
    public partial class DeploymentsController : ControllerBase
    {
        private readonly ILogger<DeploymentsController> _logger;
        private readonly IWorkflowCommandService _commandService;
        private readonly IWorkflowQueryService _queryService;
        private readonly IUserIdResolver _userIdResolver;
        private readonly IUserGroupResolver _userGroupResolver;
        private readonly ProcessAccess _access;

        public DeploymentsController(
            ILogger<DeploymentsController> logger,
            IWorkflowCommandService commandService,
            IWorkflowQueryService queryService,
            IUserIdResolver userIdResolver,
            IUserGroupResolver userGroupResolver,
            ProcessAccess access)
        {
            _logger = logger;
            _commandService = commandService;
            _queryService = queryService;
            _userIdResolver = userIdResolver;
            _userGroupResolver = userGroupResolver;
            _access = access;
        }

        [EnableRateLimiting("workflow-mutation")]
        [Authorize(Policy = FleansPolicies.RequireDeployOfProcess)]
        [HttpPost("requests", Name = "SubmitDeploymentRequest")]
        public async Task<IActionResult> Submit([FromBody] SubmitDeploymentRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.BpmnXml))
                return BadRequest(new ErrorResponse("BpmnXml is required."));
            if (!TryResolveUserId(request.RequestedBy, out var requestedBy, out var rejection))
                return rejection;

            var submitted = await _commandService.SubmitDeployment(
                request.BpmnXml, requestedBy, request.Comment, request.DeployDisabled,
                _access.ScopeOf(User, FleansPolicies.RequireDeploy));
            // 200 with the open request that already holds this XML (#1230); 201 for a new one.
            if (submitted.AlreadyOpen)
                return Ok(ToDto(submitted.Request));
            return CreatedAtRoute("GetDeploymentRequest", new { requestId = submitted.Request.Id }, ToDto(submitted.Request));
        }

        [EnableRateLimiting("read")]
        [Authorize(Policy = FleansPolicies.RequireViewerOfProcess)]
        [HttpGet("requests", Name = "ListDeploymentRequests")]
        public async Task<IActionResult> List([FromQuery] DeploymentRequestStatus? status = null, [FromQuery] int limit = 100)
        {
            var requests = await _queryService.GetDeploymentRequests(
                _access.ScopeOf(User, FleansPolicies.RequireViewer), status, Math.Clamp(limit, 1, 500));
            return Ok(requests.Select(ToDto).ToList());
        }

        [EnableRateLimiting("read")]
        [Authorize(Policy = FleansPolicies.RequireViewerOfProcess)]
        [HttpGet("requests/{requestId:guid}", Name = "GetDeploymentRequest")]
        public async Task<IActionResult> Get(Guid requestId)
        {
            var scope = _access.ScopeOf(User, FleansPolicies.RequireViewer);
            var request = await _queryService.GetDeploymentRequest(requestId, scope);
            if (request is null)
                return this.NotFoundIn(_access, scope, nameof(Get), requestId, $"Deployment request '{requestId}' not found");
            return Ok(ToDto(request));
        }

        /// <summary>The submitted BPMN XML, for reviewing what will be deployed.</summary>
        [EnableRateLimiting("read")]
        [Authorize(Policy = FleansPolicies.RequireViewerOfProcess)]
        [HttpGet("requests/{requestId:guid}/bpmn", Name = "GetDeploymentRequestBpmn")]
        public async Task<IActionResult> GetBpmn(Guid requestId)
        {
            var scope = _access.ScopeOf(User, FleansPolicies.RequireViewer);
            var request = await _queryService.GetDeploymentRequest(requestId, scope);
            if (request is null)
                return this.NotFoundIn(_access, scope, nameof(GetBpmn), requestId, $"Deployment request '{requestId}' not found");
            return Content(request.BpmnXml, "application/xml");
        }

        [EnableRateLimiting("admin")]
        [Authorize(Policy = FleansPolicies.RequireAdminOfProcess)]
        [HttpPost("requests/{requestId:guid}/approve", Name = "ApproveDeploymentRequest")]
        public async Task<IActionResult> Approve(Guid requestId, [FromBody] ApproveDeploymentRequest? request)
        {
            if (!TryResolveUserId(request?.UserId, out var userId, out var rejection))
                return rejection;

            var userGroups = _userGroupResolver.Resolve(HttpContext, request?.UserGroups);
            var approved = await _commandService.ApproveDeployment(requestId, userId, userGroups, request?.Comment,
                _access.ScopeOf(User, FleansPolicies.RequireAdmin));
            return Ok(ToDto(approved));
        }

        [EnableRateLimiting("admin")]
        [Authorize(Policy = FleansPolicies.RequireAdminOfProcess)]
        [HttpPost("requests/{requestId:guid}/reject", Name = "RejectDeploymentRequest")]
        public async Task<IActionResult> Reject(Guid requestId, [FromBody] RejectDeploymentRequest request)
        {
            if (string.IsNullOrWhiteSpace(request?.Reason))
                return BadRequest(new ErrorResponse("Reason is required."));
            if (!TryResolveUserId(request.UserId, out var userId, out var rejection))
                return rejection;

            var userGroups = _userGroupResolver.Resolve(HttpContext, request.UserGroups);
            var rejected = await _commandService.RejectDeployment(requestId, userId, userGroups, request.Reason,
                _access.ScopeOf(User, FleansPolicies.RequireAdmin));
            return Ok(ToDto(rejected));
        }

        [EnableRateLimiting("admin")]
        [Authorize(Policy = FleansPolicies.RequireDeployOfProcess)]
        [HttpPost("requests/{requestId:guid}/withdraw", Name = "WithdrawDeploymentRequest")]
        public async Task<IActionResult> Withdraw(Guid requestId, [FromBody] WithdrawDeploymentRequest? request)
        {
            if (!TryResolveUserId(request?.UserId, out var userId, out var rejection))
                return rejection;

            var withdrawn = await _commandService.WithdrawDeployment(
                requestId, userId, _access.ScopeOf(User, FleansPolicies.RequireDeploy));
            return Ok(ToDto(withdrawn));
        }

        /// <summary>Deploys an approved request whose last deploy attempt failed.</summary>
        [EnableRateLimiting("admin")]
        [Authorize(Policy = FleansPolicies.RequireAdminOfProcess)]
        [HttpPost("requests/{requestId:guid}/retry", Name = "RetryDeploymentRequest")]
        public async Task<IActionResult> Retry(Guid requestId)
        {
            var retried = await _commandService.RetryDeployment(requestId, _access.ScopeOf(User, FleansPolicies.RequireAdmin));
            return Ok(ToDto(retried));
        }

        private bool TryResolveUserId(string? bodyUserId, out string userId,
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
                    LogUserIdMismatch();
                    rejection = StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse("UserId does not match the authenticated user"));
                    return false;
                case UserIdResolutionStatus.NoIdentityClaim:
                    LogNoIdentityClaim();
                    rejection = StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse("Authenticated user has no user id claim"));
                    return false;
                default:
                    rejection = BadRequest(new ErrorResponse("UserId is required"));
                    return false;
            }
        }

        private static DeploymentRequestDto ToDto(DeploymentRequestState r) => new(
            r.Id, r.ProcessDefinitionKey, r.RequestedBy, r.RequestedAt, r.Comment, r.RequiredApprovals,
            ToDto(r.Approvals), r.Status.ToString(), r.DeployDisabled, r.ClosedBy, r.CloseReason,
            r.DeployedVersion, r.DeployError, r.ReviewerGroups, r.Warnings);

        private static DeploymentRequestDto ToDto(DeploymentRequestSummary r) => new(
            r.Id, r.ProcessDefinitionKey, r.RequestedBy, r.RequestedAt, r.Comment, r.RequiredApprovals,
            ToDto(r.Approvals), r.Status.ToString(), r.DeployDisabled, r.ClosedBy, r.CloseReason,
            r.DeployedVersion, r.DeployError, r.ReviewerGroups);

        private static List<DeploymentApprovalDto> ToDto(List<DeploymentApproval> approvals) =>
            approvals.Select(a => new DeploymentApprovalDto(a.UserId, a.ApprovedAt, a.Comment)).ToList();

        [LoggerMessage(EventId = 8200, Level = LogLevel.Warning,
            Message = "Deployment request action rejected: body UserId does not match the authenticated user")]
        private partial void LogUserIdMismatch();

        [LoggerMessage(EventId = 8201, Level = LogLevel.Warning,
            Message = "Deployment request action rejected: the authenticated user has no user id claim")]
        private partial void LogNoIdentityClaim();
    }
}
