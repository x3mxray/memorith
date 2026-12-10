using System.ComponentModel.DataAnnotations;

namespace Memorith.Admin.Guests;

/// <summary>The Memory Inspector's polling (<c>Admin:Inspector</c>, T4d.7).</summary>
public sealed class MemoryInspectorOptions
{
    public const string SectionName = "Admin:Inspector";

    /// <summary>How often an open inspector reads the guest's new fact changes. The demo's target is ≤ 10 s from a chat turn.</summary>
    [Range(typeof(TimeSpan), "00:00:00.050", "00:10:00")]
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a change that arrived while the inspector was open stays marked as new.</summary>
    [Range(typeof(TimeSpan), "00:00:00", "01:00:00")]
    public TimeSpan HighlightFor { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most changes the feed keeps; older ones drop off the bottom.</summary>
    [Range(1, 500)]
    public int MaxChanges { get; set; } = 40;
}
