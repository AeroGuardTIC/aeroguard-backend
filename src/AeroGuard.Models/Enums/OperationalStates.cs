namespace AeroGuard.Models.Enums;

/// <summary>D13 mission lifecycle. Processing/error/request states are deliberately NOT lifecycle values.</summary>
public enum MissionState
{
    Draft = 1,
    Active = 2,
    Completed = 3,
    Archived = 4,
}

/// <summary>D13 flight lifecycle. Upload/AI/review progress stay on separate axes (S07 §07.5).</summary>
public enum FlightState
{
    Planned = 1,
    Uploaded = 2,
    Analyzed = 3,
    Reviewed = 4,
    Completed = 5,
}

/// <summary>S06 mission grant: Viewer reads; Editor also edits, uploads, runs AI and reviews (never shares or changes state).</summary>
public enum ShareGrant
{
    Viewer = 1,
    Editor = 2,
}
