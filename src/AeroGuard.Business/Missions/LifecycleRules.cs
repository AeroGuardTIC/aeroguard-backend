using AeroGuard.Models.Enums;

namespace AeroGuard.Business.Missions;

public enum TransitionDecision
{
    Allowed,
    InvalidState,   // edge not available through this API (or not approved yet)
    Forbidden,      // edge exists but this actor may not execute it
    ReasonRequired,
}

/// <summary>
/// Approved D13/D60/D61 edges only. Undecided edges (OPS-G02/G19) are deliberately absent:
/// flight Planned→Uploaded→Analyzed→Reviewed are system-derived later (upload/AI/review), archive is a
/// SPHI decision without the owner request workflow yet, and archive restore is not implemented.
/// </summary>
public static class LifecycleRules
{
    public static TransitionDecision Mission(MissionState from, MissionState to, bool isOwner, bool isSphi, bool hasReason) =>
        (from, to) switch
        {
            (MissionState.Draft, MissionState.Active) => isOwner || isSphi ? TransitionDecision.Allowed : TransitionDecision.Forbidden,
            (MissionState.Active, MissionState.Completed) => isOwner || isSphi ? TransitionDecision.Allowed : TransitionDecision.Forbidden,
            // D60: reopen a completed mission (Owner or authorized SPHI), with a recorded reason.
            (MissionState.Completed, MissionState.Active) => !(isOwner || isSphi) ? TransitionDecision.Forbidden
                : hasReason ? TransitionDecision.Allowed : TransitionDecision.ReasonRequired,
            // D04/D62: archive is a SPHI decision; an owner archive *request* is not executable.
            (MissionState.Completed, MissionState.Archived) => !isSphi ? TransitionDecision.Forbidden
                : hasReason ? TransitionDecision.Allowed : TransitionDecision.ReasonRequired,
            _ => TransitionDecision.InvalidState,
        };

    public static TransitionDecision Flight(FlightState from, FlightState to, bool isOwner, bool isSphi, bool hasReason, MissionState parent) =>
        (from, to) switch
        {
            // Completion is never automatic; Owner/SPHI only, after review; parent must be Active.
            (FlightState.Reviewed, FlightState.Completed) => !(isOwner || isSphi) ? TransitionDecision.Forbidden
                : parent == MissionState.Active ? TransitionDecision.Allowed : TransitionDecision.InvalidState,
            // D61: reopen a completed flight only while the parent mission is Active.
            (FlightState.Completed, FlightState.Reviewed) => !(isOwner || isSphi) ? TransitionDecision.Forbidden
                : parent != MissionState.Active ? TransitionDecision.InvalidState
                : hasReason ? TransitionDecision.Allowed : TransitionDecision.ReasonRequired,
            _ => TransitionDecision.InvalidState,
        };

    public static bool MissionEditable(MissionState state) => state is MissionState.Draft or MissionState.Active;
}
