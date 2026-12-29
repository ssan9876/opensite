namespace OpenSite.Protocol;

// Operating system deployment: what a computer in Windows PE and the site say to each other.

public static class StepTypes
{
    public const string Group = "group", Command = "run-command", PowerShell = "run-powershell", Variable = "set-variable", Restart = "restart", Partition = "partition-disk", Image = "apply-image",
        Settings = "windows-settings", Agent = "setup-agent", App = "install-application", Program = "install-package", Domain = "join-domain",
        Drivers = "apply-drivers", AutoDrivers = "auto-apply-drivers", Content = "download-content", Prepare = "prepare-capture", Capture = "capture-image", BitLocker = "enable-bitlocker", Network = "network-settings", Updates = "install-updates";
    /// <summary>Steps that work in Windows PE only, before "setup-agent".</summary>
    public static readonly string[] Before = [Partition, Image, Settings, Drivers, AutoDrivers];
    /// <summary>Steps that need the installed Windows, after "setup-agent".</summary>
    public static readonly string[] After = [App, Program, Domain, Network, Updates, BitLocker, Restart, Prepare];
    public static readonly string[] All = [Group, Command, PowerShell, Variable, Content, .. Before, Agent, .. After, Capture];
    /// <summary>Settings that are stored encrypted. The computer asks for each one at the moment it needs it.</summary>
    public static readonly (string Type, string Setting)[] Secrets = [(Settings, "adminPassword"), (Settings, "productKey"), (Domain, "password")];
}

/// <summary>Kind: all, any or none (of Items); variable (Test: equals, not-equals, exists, missing, version); or rule, the same tests as for detecting applications.</summary>
public sealed record OsdCondition(string Kind, OsdCondition[]? Items = null, string? Variable = null, string? Test = null, string? Value = null, DetectionRule? Rule = null);
public sealed record OsdStep(string Id, string Type, string Name, bool Disabled = false, bool ContinueOnError = false, OsdCondition? Condition = null, Dictionary<string, string>? Settings = null, OsdStep[]? Children = null)
{
    public string Get(string name) => Settings?.GetValueOrDefault(name) ?? "";
    /// <summary>This step and everything below it, in the order in which it runs.</summary>
    public IEnumerable<OsdStep> Tree() => [this, .. (Children ?? []).SelectMany(c => c.Tree())];
}

/// <summary>HardwareId is the SMBIOS UUID. Nothing here is proof of identity; firmware will say anything it is told to.</summary>
public sealed record OsdIdentity(string? HardwareId, string[] Macs, string Name, string? SerialNumber, string? Manufacturer, string? Model, string Architecture, string[] Addresses);
public sealed record OsdAsk(OsdIdentity Identity, string? Password, int? Deployment = null, string? Nonce = null, string? Key = null);
public sealed record OsdOffer(int Deployment, string Name, string Description, bool Required);
public sealed record OsdOffers(bool PasswordNeeded, string? Computer, bool CommandPrompt, OsdOffer[] Items);
/// <summary>File is the path inside the manifest.</summary>
public sealed record OsdImage(int Id, string Name, string Manifest, long Size, string File, string Architecture);
public sealed record OsdJob(Guid Run, string Nonce, string Name, string? ComputerName, OsdStep[] Steps, OsdImage[] Images, AppDef[] Apps, ProgramDef[] Programs, OsdPackage[]? Packages = null, OsdBoot? Boot = null, OsdVariable[]? Variables = null);
/// <summary>Hidden values never appear in a log.</summary>
public sealed record OsdVariable(string Name, string Value, bool Hidden);
/// <summary>The Windows PE of the sequence, for computers that go into it from their own disk.</summary>
public sealed record OsdBoot(OsdPackage Image, int Index, BootDrivers[] Drivers);
/// <summary>Answer to a computer that wants to start from Windows: either the run itself, or the Windows PE in which it asks again.</summary>
public sealed record OsdBegin(OsdStart? Start, OsdBoot? Boot, string? Key = null);
public sealed record OsdUpload(long Offset);
public sealed record OsdCaptured(string Name, string Hash, long Size);
public sealed record OsdPackage(int Id, string Name, string Manifest, long Size);
/// <summary>What this computer consists of, for choosing its drivers.</summary>
public sealed record OsdDevices(string Manufacturer, string Model, string Architecture, string[] HardwareIds);
/// <summary>Folders are those inside the package that are needed. An empty name means everything.</summary>
public sealed record OsdDriverSet(OsdPackage Package, string[] Folders);
public sealed record OsdDrivers(OsdDriverSet[] Sets);
/// <summary>Secret lets this one run report, download its files and fetch its passwords.</summary>
public sealed record OsdStart(SignedPolicy Job, string Secret);
public sealed record OsdProgress(string State, int Step, int Steps, string Text, int? Percent, string Log);
public sealed record OsdSecretRequest(string Step, string Setting);
public sealed record OsdSecret(string Value);
/// <param name="KeyId">The ID that Windows shows when it asks for the recovery password.</param>
public sealed record RecoveryKey(string Drive, string KeyId, string Password);

// Starting computers from the network
/// <param name="Resume">Go on with this run, whose state is on the disk.</param>
/// <param name="Deployment">Start this one without asking.</param>
public sealed record BootConfig(string Server, int Port, byte[] Authority, string[] Addresses, Guid? Resume = null, int? Deployment = null, string? Key = null);
public sealed record BootFile(string Name, string Hash);
/// <summary>Drivers that Windows PE itself needs, for network and storage.</summary>
public sealed record BootDrivers(string Manifest, string[] Folders);
public sealed record BootImage(int Id, string Manifest, int Index, BootDrivers[]? Drivers = null);
public sealed record PxeSettings(int DelaySeconds, BootImage[] Images, BootFile[] Files, BootConfig Config);
public sealed record PxeQuestion(string Mac, string[] Ids);
/// <summary>Image is 0 if this computer has nothing to install.</summary>
public sealed record PxeAnswer(int Image, bool Required, string Name);
