namespace Baxy.App;

/// <summary>
/// Contract between the Field view and the WPF shell: when a turn or a voice
/// control is admitted.
/// </summary>
internal static class FieldBridgeContract
{
    internal const string AgentNotReadyError = "agent_not_ready";

    internal const int AgentNotReadyStatus = 409;

    /// <summary>VYT1: a turn runs (the person's, by voice or typed, or a heartbeat's): BAXY is ready and busy.</summary>
    internal const string TurnInProgressError = "turn_in_progress";

    /// <summary>
    /// Chat and voice stay closed until the shell has a verified ready
    /// terminal. A rejected turn is never submitted. VYT1 (sesiones del 17-11, grupo 15): one refused because a turn
    /// runs says so (turn_in_progress), not «agent_not_ready»: the view tells the person their typed request was the
    /// one left, as it tells a voice request dropped while busy.
    /// </summary>
    internal static bool TryAcceptTurn(
        bool isReady,
        bool isBusy,
        string? text,
        out string error,
        out int status)
    {
        if (!isReady || isBusy)
        {
            (error, status) = NotTaken(isReady, isBusy);
            return false;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "invalid_text";
            status = 400;
            return false;
        }

        error = string.Empty;
        status = 200;
        return true;
    }

    /// <summary>
    /// What a request the turn did not take is told as: not ready, or a turn already running. VYT1: also one the bridge
    /// had let through and a turn took first (BAXY waking from rest while a voice turn started), which was answered
    /// «accepted» with nothing run. I163 (RVT15 A1.3): «a turn runs» only when one does; not taken with none running
    /// (the engine gone between the check and the turn) is «not ready».
    /// </summary>
    internal static (string Error, int Status) NotTaken(bool isReady, bool isBusy) =>
        isReady && isBusy ? (TurnInProgressError, 409) : (AgentNotReadyError, AgentNotReadyStatus);

    internal static bool TryAcceptVoiceControl(bool isReady, out string error, out int status)
    {
        if (!isReady)
        {
            error = AgentNotReadyError;
            status = AgentNotReadyStatus;
            return false;
        }

        error = string.Empty;
        status = 200;
        return true;
    }
}
