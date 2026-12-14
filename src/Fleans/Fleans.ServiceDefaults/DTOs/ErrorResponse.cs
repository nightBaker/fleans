using System.Text.Json.Serialization;

namespace Fleans.ServiceDefaults.DTOs;

/// <param name="Error">What went wrong, for a person.</param>
/// <param name="Code">For a client to act on, where one answer status covers several cases
/// (<c>approvals-required</c> on a direct deploy). Left out of the JSON when null.</param>
public record ErrorResponse(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Code = null);
