using Fleans.ServiceDefaults.Authorization;
using Microsoft.AspNetCore.Authorization;
using Fleans.Api.Authorization;
using Fleans.Application;
using Fleans.ServiceDefaults.DTOs;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Newtonsoft.Json;

namespace Fleans.Api.Controllers
{
    // Policies are per action: a class-level one would be required in addition to the action's own,
    // so RequireOperator here would keep starter out of start/message/signal (#1268) and viewer out
    // of the variables read (#1267).
    [ApiController]
    [Route("[controller]")]
    public class ExecutionController : ControllerBase
    {
        private readonly IWorkflowCommandService _commandService;
        private readonly ProcessAccess _access;

        public ExecutionController(IWorkflowCommandService commandService, ProcessAccess access)
        {
            _commandService = commandService;
            _access = access;
        }

        [Authorize(Policy = FleansPolicies.RequireStartOfProcess)]
        [EnableRateLimiting("workflow-mutation")]
        [HttpPost("start", Name = "StartWorkflow")]
        public async Task<IActionResult> StartWorkflow([FromBody] StartWorkflowRequest request)
        {
            var byKey = !string.IsNullOrWhiteSpace(request?.WorkflowId);
            var byDefinitionId = !string.IsNullOrWhiteSpace(request?.ProcessDefinitionId);
            if (byKey == byDefinitionId)
            {
                return BadRequest(new ErrorResponse(byKey
                    ? "Send either WorkflowId or ProcessDefinitionId, not both"
                    : "WorkflowId or ProcessDefinitionId is required"));
            }

            var initialVariables = request!.Variables != null
                ? VariableConverter.ToExpandoObject(request.Variables)
                : null;

            try
            {
                var scope = _access.ScopeOf(User, FleansPolicies.RequireStart);
                // ProcessDefinitionId pins one version (#1239): a malformed id is a 400, an unknown
                // one a 404 and a disabled process a 409, through GlobalExceptionHandler.
                var instanceId = byDefinitionId
                    ? await _commandService.StartWorkflowByProcessDefinitionId(
                        request.ProcessDefinitionId!, scope, request.BusinessId, initialVariables)
                    : await _commandService.StartWorkflow(request.WorkflowId!, scope, initialVariables, request.BusinessId);
                return Ok(new StartWorkflowResponse(instanceId));
            }
            catch (StartOutcomeUnknownException ex)
            {
                // The start outlasted the grain-call timeout but may still be running (#1040):
                // 202 with the id, so the caller looks the instance up instead of starting another.
                return Accepted(new StartWorkflowResponse(ex.WorkflowInstanceId));
            }
        }

        [Authorize(Policy = FleansPolicies.RequireStartOfProcess)]
        [EnableRateLimiting("workflow-mutation")]
        [HttpPost("message", Name = "SendMessage")]
        public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.MessageName))
                return BadRequest(new ErrorResponse("MessageName is required"));

            var variables = VariableConverter.ToExpandoObject(request.Variables);

            var result = await _commandService.SendMessage(
                request.MessageName, request.CorrelationKey, variables, _access.ScopeOf(User, FleansPolicies.RequireStart),
                request.BusinessId, request.IdempotencyKey, request.CorrelationKeys);

            if (!result.Delivered)
                return NotFound(new ErrorResponse(
                    $"No subscription or start event found for message '{request.MessageName}'"));

            return Ok(new SendMessageResponse(result.Delivered, result.WorkflowInstanceIds, result.Correlated));
        }

        [Authorize(Policy = FleansPolicies.RequireStartOfProcess)]
        [EnableRateLimiting("workflow-mutation")]
        [HttpPost("signal", Name = "SendSignal")]
        public async Task<IActionResult> SendSignal([FromBody] SendSignalRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.SignalName))
                return BadRequest(new ErrorResponse("SignalName is required"));

            var result = await _commandService.SendSignal(request.SignalName, _access.ScopeOf(User, FleansPolicies.RequireStart));

            if (result.DeliveredCount == 0 && (result.WorkflowInstanceIds == null || result.WorkflowInstanceIds.Count == 0))
                return NotFound(new ErrorResponse(
                    $"No subscription or start event found for signal '{request.SignalName}'"));

            return Ok(new SendSignalResponse(result.DeliveredCount, result.WorkflowInstanceIds));
        }

        [Authorize(Policy = FleansPolicies.RequireOperatorOfProcess)]
        [EnableRateLimiting("workflow-mutation")]
        [HttpPost("evaluate-conditions", Name = "EvaluateConditions")]
        public async Task<IActionResult> EvaluateConditions([FromBody] EvaluateConditionsRequest request)
        {
            if (request == null)
                return BadRequest(new ErrorResponse("Request body is required"));

            if (request.Variables == null || request.Variables.Count == 0)
                return BadRequest(new ErrorResponse("Variables are required for condition evaluation"));

            var variables = VariableConverter.ToExpandoObject(request.Variables);
            var result = await _commandService.EvaluateConditions(
                request.WorkflowId, variables, _access.ScopeOf(User, FleansPolicies.RequireOperator));
            return Ok(new EvaluateConditionsResponse(result.StartedInstanceIds, result.Errors));
        }

        [Authorize(Policy = FleansPolicies.RequireOperatorOfProcess)]
        [EnableRateLimiting("task-operation")]
        [HttpPost("complete-activity", Name = "CompleteActivity")]
        public async Task<IActionResult> CompleteActivity([FromBody] CompleteActivityRequest request)
        {
            if (request == null || request.WorkflowInstanceId == Guid.Empty)
                return BadRequest(new ErrorResponse("WorkflowInstanceId is required"));
            if (string.IsNullOrWhiteSpace(request.ActivityId))
                return BadRequest(new ErrorResponse("ActivityId is required"));

            var variables = VariableConverter.ToExpandoObject(request.Variables);

            var scope = _access.ScopeOf(User, FleansPolicies.RequireOperator);
            if (request.ActivityInstanceId is { } activityInstanceId && activityInstanceId != Guid.Empty)
                await _commandService.CompleteActivity(request.WorkflowInstanceId, request.ActivityId, activityInstanceId, variables, scope);
            else
                await _commandService.CompleteActivity(request.WorkflowInstanceId, request.ActivityId, variables, scope);
            return Ok();
        }

        [Authorize(Policy = FleansPolicies.RequireOperatorOfProcess)]
        [EnableRateLimiting("task-operation")]
        [HttpPost("fail-activity", Name = "FailActivity")]
        public async Task<IActionResult> FailActivity([FromBody] FailActivityRequest request)
        {
            if (request == null || request.WorkflowInstanceId == Guid.Empty)
                return BadRequest(new ErrorResponse("WorkflowInstanceId is required"));
            if (string.IsNullOrWhiteSpace(request.ActivityId))
                return BadRequest(new ErrorResponse("ActivityId is required"));
            if (request.ActivityInstanceId == Guid.Empty)
                return BadRequest(new ErrorResponse("ActivityInstanceId is required"));
            if (string.IsNullOrWhiteSpace(request.ErrorCode))
                return BadRequest(new ErrorResponse("ErrorCode is required"));

            var variables = request.Variables is null ? null : VariableConverter.ToExpandoObject(request.Variables);

            await _commandService.FailActivity(request.WorkflowInstanceId, request.ActivityId,
                request.ActivityInstanceId, request.ErrorCode, request.ErrorMessage ?? request.ErrorCode, variables,
                _access.ScopeOf(User, FleansPolicies.RequireOperator));
            return Ok();
        }

        // Read from the instance, not the read model: a worker holding a deferred task (#1013) asks
        // whether it is still waiting, and a lagging answer would make it drop a live task. 404 = no
        // longer active. A POST-free read, but rate-limited with the calls it sits between.
        [Authorize(Policy = FleansPolicies.RequireViewerOfProcess)]
        [EnableRateLimiting("task-operation")]
        [HttpGet("{workflowInstanceId:guid}/activities/{activityInstanceId:guid}/variables", Name = "GetActiveActivityVariables")]
        public async Task<IActionResult> GetActiveActivityVariables(Guid workflowInstanceId, Guid activityInstanceId)
        {
            var scope = _access.ScopeOf(User, FleansPolicies.RequireViewer);
            var variables = await _commandService.GetActiveActivityVariables(workflowInstanceId, activityInstanceId, scope);
            return variables is null
                ? this.NotFoundIn(_access, scope, nameof(GetActiveActivityVariables), workflowInstanceId, "The activity instance is not active")
                : Content(JsonConvert.SerializeObject(variables), "application/json");
        }
    }
}
