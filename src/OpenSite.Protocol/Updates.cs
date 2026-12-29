namespace OpenSite.Protocol;

public static class UpdateKinds
{
    public const string Security = "security", Critical = "critical", Definition = "definition", Update = "update", Rollup = "rollup", Tool = "tool", Feature = "feature", ServicePack = "servicepack", Driver = "driver", Other = "other";
    public static readonly string[] All = [Security, Critical, Definition, Update, Rollup, Tool, Feature, ServicePack, Driver, Other];
    /// <summary>What a computer should normally have. New versions of Windows and drivers are a decision of their own.</summary>
    public static readonly string[] Usual = [Security, Critical, Definition, Update, Rollup, Tool];

    /// <summary>Windows names the classes in its own language, so they are recognised by their IDs. An unknown one is Other, which nothing installs by itself.</summary>
    public static string Of(IEnumerable<string> classes)
    {
        foreach (var c in classes)
            switch (c.ToLowerInvariant())
            {
                case "0fa1201d-4330-4fa8-8ae9-b877473b6441": return Security;
                case "e6cf1350-c01b-414d-a61f-263d14d133b4": return Critical;
                case "e0789628-ce08-4437-be74-2495b842f43b": return Definition;
                case "cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83": return Update;
                case "28bc880e-0592-4cbf-8f95-c79b17911d5f": return Rollup;
                case "b4832bd8-e735-4761-8daf-37f882276dab": return Tool;
                case "b54e7d24-7add-428f-8b75-90a396fa584f": return Feature;
                case "68c5b0a3-d1a6-4553-ae49-01d3a7827828": return ServicePack;
                case "ebfc1fc5-71a4-4f7b-9aca-3b9a503104a0": return Driver;
            }
        return Other;
    }
}

public static class UpdateStates
{
    public const string Needed = "Needed", Downloaded = "Downloaded", Installing = "Installing", Installed = "Installed", RestartNeeded = "Restart needed", Failed = "Failed";
    public static readonly string[] All = [Needed, Downloaded, Installing, Installed, RestartNeeded, Failed];
}

/// <summary>An update that Windows Update offers to this computer. Optional means that Windows itself would not install it without being asked, for example a preview.</summary>
public sealed record UpdateFound(string Id, string Title, string Kb, string Kind, string Severity, long Size, DateTimeOffset Released, bool Optional);
public sealed record UpdateResult(string Id, string State, int? Code, string? Message, DateTimeOffset At);
/// <summary>Needed is everything that is not installed; Results is what the agent did. Error says why the last look failed.</summary>
public sealed record UpdateReport(DateTimeOffset? ScannedAt, string? Error, UpdateFound[] Needed, UpdateResult[] Results);

/// <summary>One update that this computer should install: people may from Available on, and it happens by itself at the deadline.</summary>
public sealed record UpdateOrder(string Id, DateTimeOffset Available, DateTimeOffset Deadline);
/// <summary>Control switches off the automatic updates of Windows, so that the ring decides. Minutes is how long a maintenance window must still be open.</summary>
public sealed record UpdatePolicy(string Ring, int ScanHours, UpdateOrder[] Orders, bool AnyTime, bool Restart, bool Quiet, int Minutes, bool Control, MaintenanceWindow[] Windows, int RestartMinutes);
