namespace AeroGuard.Models.Enums;

/// <summary>
/// Human verdict on ONE AI detection (S09 §09.4 candidate names, chosen by Thikal 2026-11-19).
/// A human judgement of the shown AI result, never a certified field visit or confirmed breeding site.
/// </summary>
public enum DetectionVerdict
{
    Correct = 1,
    FalsePositive = 2,
    WrongClass = 3,
    Unsure = 4,
}

public enum ReviewDisputeState
{
    Open = 1,
    Resolved = 2,
}

public enum ReviewDisputeAction
{
    Opened = 1,
    Resolved = 2,
    Reopened = 3,
}

/// <summary>Inspection report content classification (S10 §10.3). FINAL needs the readiness rules; it is not a field sign-off.</summary>
public enum ReportKind
{
    Draft = 1,
    Final = 2,
}
