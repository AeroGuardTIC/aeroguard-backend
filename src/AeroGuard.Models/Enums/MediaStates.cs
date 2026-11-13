namespace AeroGuard.Models.Enums;

public enum MediaKind
{
    Image = 1,
    Video = 2,
}

/// <summary>Frame-extraction processing axis (separate from the D13 flight lifecycle).</summary>
public enum MediaProcessingState
{
    NotRequired = 0, // images
    Pending = 1,
    Processing = 2,
    Completed = 3,
    Failed = 4,
    Blocked = 5,     // no approved extraction engine available; nothing was extracted
}
