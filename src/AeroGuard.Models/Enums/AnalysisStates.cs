namespace AeroGuard.Models.Enums;

/// <summary>How the frozen selection was chosen (S08 §08.3 SINGLE / SELECTED / ALL).</summary>
public enum AnalysisSelectionMode { Single, Selected, All }

/// <summary>
/// Whole-job aggregate (S03/S07 draft vocabulary QUEUED/PROCESSING/PARTIAL/FAILED/COMPLETE).
/// Persisted casing and wire mapping are Section 11 items; a Complete job does NOT mean the flight is Reviewed.
/// </summary>
public enum AnalysisJobState { Queued, Processing, Partial, Failed, Complete }

/// <summary>
/// Internal, PROVISIONAL technical state of one analysis attempt (S08 §08.4: the public attempt enum is NOT FROZEN).
/// These are not D33 image results: no DETECTED / LOW_CONFIDENCE / NO_DETECTION classification is made here.
/// </summary>
public enum AnalysisAttemptState { Queued, Processing, Completed, Failed, Blocked }

/// <summary>Where a result came from. MOCK is synthetic and must never be presented as AI inference.</summary>
public enum InferenceProvenance { Mock, Real }
