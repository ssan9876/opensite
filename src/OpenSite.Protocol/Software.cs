namespace OpenSite.Protocol;

/// <summary>
/// One test for "is it installed?". Kind: file (Path is the file or folder), registry (Path is the key, Name the value), msi (Path is the product code),
/// script (Path is PowerShell text; success with any output means installed). Test: exists, equals, or version (at least Value).
/// </summary>
public sealed record DetectionRule(string Kind, string Path, string? Name, string Test, string? Value, bool Wow64);
/// <summary>Null means "does not matter". Edition is workstation or server.</summary>
public sealed record AppRequirements(int? MinBuild, string[]? Architectures, string? Edition, int? MinMemoryMb, int? MinDiskMb);
/// <summary>AsUser: commands and detection run as the signed-in user, without administrator rights. HasContent without a Manifest means that the site is still reading the files.</summary>
public sealed record AppType(int Id, string Name, bool HasContent, string? Manifest, long Size, string Install, string? Uninstall, int TimeoutMinutes, int[] SuccessCodes, int[] RestartCodes, DetectionRule[] Detection, AppRequirements Needs, bool AsUser = false);
public sealed record AppLink(int App, bool Uninstall);
/// <summary>Types are in order of preference. Supersedes also lists what the replaced applications replaced.</summary>
public sealed record AppDef(int Id, string Name, string Publisher, string Version, string Description, AppType[] Types, int[] Needs, AppLink[] Supersedes);
public sealed record ProgramDef(int Id, string Name, string Package, string? Manifest, long Size, string Command, int TimeoutMinutes, int[] SuccessCodes, int[] RestartCodes);
/// <summary>
/// Exactly one of App, Program and Sequence is set. RunNo goes up when an administrator asks to run it again; DoneRun is the last run that the site knows has finished,
/// so a program does not run twice after the agent was reinstalled. DoneAt is when that was. Early downloads the files before the deadline.
/// </summary>
public sealed record Deployment(int Id, int? App, ProgramDef? Program, bool Uninstall, bool Required, DateTimeOffset Available, DateTimeOffset? Deadline, bool AnyTime, bool Restart, bool Quiet, int RunNo, int DoneRun, SequenceDef? Sequence = null,
    RepeatRule? Repeat = null, bool Early = false, DateTimeOffset? DoneAt = null);
/// <summary>For programs: runs again every so many days, weeks or months, counted from the deadline in the computer's own time.</summary>
public sealed record RepeatRule(string Unit, int Every);
/// <summary>A task sequence that starts from Windows. Erases means that nothing on the disk survives it.</summary>
public sealed record SequenceDef(string Name, string Description, bool Erases, bool Captures = false);
/// <summary>Weekly maintenance window in the computer's own time. Days: 1 is Sunday, 2 Monday, 4 Tuesday and so on. Start is minutes after midnight.</summary>
public sealed record MaintenanceWindow(int Days, int Start, int Minutes);
public sealed record SoftwarePolicy(AppDef[] Apps, Deployment[] Deployments, MaintenanceWindow[] Windows, int RestartMinutes);

public sealed record DeploymentStatus(int Deployment, int RunNo, string State, int? Code, string? Message, DateTimeOffset At);
public sealed record SoftwareReport(DeploymentStatus[] Items);
public sealed record ContentRequest(string Manifest);
/// <summary>Best place first.</summary>
public sealed record ContentAccess(SignedPolicy Ticket, ContentLocation[] Locations);

public static class SoftwareStates
{
    public const string Waiting = "Waiting", Available = "Available", Downloading = "Downloading", Running = "Running", Succeeded = "Succeeded", RestartNeeded = "Restart needed", Failed = "Failed", NotApplicable = "Requirements not met", Skipped = "Skipped";
    public static readonly string[] All = [Waiting, Available, Downloading, Running, Succeeded, RestartNeeded, Failed, NotApplicable, Skipped];
}
