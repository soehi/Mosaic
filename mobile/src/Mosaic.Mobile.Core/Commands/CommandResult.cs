namespace Mosaic.Mobile.Core.Commands;

public enum CommandOutcome
{
    Applied = 0,
    Replayed,
    AlreadyApplied,
    Conflict,
    NotFound,
    NotReady,
    SessionExpired,
    Offline,
    RateLimited,
    ServerError,
    Protocol,
    Cancelled,
    Queued,
    Unknown,
    Rejected,
    CapabilityUnsupported,
}

public sealed record CommandResult(CommandOutcome Outcome, string Message)
{
    public bool IsSuccess => Outcome is CommandOutcome.Applied or CommandOutcome.Replayed or CommandOutcome.AlreadyApplied or CommandOutcome.Queued;
}
