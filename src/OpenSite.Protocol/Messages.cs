using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OpenSite.Protocol;

public sealed record SystemIdentity(string Name, string? Domain, string? HardwareId, string? SerialNumber, string Architecture);
public sealed record EnrollRequest(string Token, byte[] Csr, SystemIdentity Identity, string AgentVersion);
public sealed record EnrollResponse(Guid DeviceId, string SiteCode, byte[] Certificate);
public sealed record RenewRequest(byte[] Csr);
public sealed record RenewResponse(byte[] Certificate);

/// <summary>Nonce is random for each check-in. The signed policy must repeat it, so an old policy cannot be replayed.</summary>
public sealed record CheckIn(string Nonce, string AgentVersion, string Name, string? Domain, string? User, string[] Addresses, long[] Completed, string? AdSite = null, string? UpgradeProblem = null);
public sealed record AgentAction(long Id, string Type);
/// <summary>Upgrade is a signed ProgramUpdate, present when this agent is old. Agents start it at a random moment within so many minutes.</summary>
public sealed record Policy(Guid DeviceId, string Nonce, int CheckInMinutes, int InventoryHours, AgentAction[] Actions, SoftwarePolicy? Software = null, SignedPolicy? Upgrade = null, int UpgradeWithin = 0, UpdatePolicy? Updates = null);
public sealed record SignedPolicy(byte[] Payload, byte[] Signature, byte[] Certificate);

/// <summary>Inventory class name to rows; each row is an object of simple values.</summary>
public sealed record InventoryReport(Dictionary<string, JsonArray> Classes);
public sealed record ErrorResponse(string? Error);

// Distribution points. They connect to the site server like agents do, and keep their own copy of the content assigned to them.
public sealed record DpEnrollRequest(string Token, byte[] Csr, string Platform, string Version);
/// <summary>One package that this distribution point should hold. A higher ValidateNo than last time asks for a check of the stored data.</summary>
public sealed record DpItem(int Package, string Name, string Manifest, long Size, int ValidateNo);
/// <summary>Hours are 0-23 in the distribution point's own time zone; null means any time.</summary>
public sealed record DpPolicy(Guid DpId, string Nonce, DpItem[] Items, int? LimitMbps, int? HoursStart, int? HoursEnd, int ValidateDays, PxeSettings? Pxe = null, SignedPolicy? Upgrade = null);
public sealed record DpItemStatus(int Package, string Manifest, string State, long Done, string? Error, int ValidateNo, DateTimeOffset? Validated);
public sealed record DpCheckIn(string Nonce, string Version, string Platform, int Port, long FreeBytes, long TotalBytes, DpItemStatus[] Items, string? Pxe = null, string? UpgradeProblem = null);
public static class DpStates { public const string Waiting = "Waiting", Downloading = "Downloading", Validating = "Validating", Complete = "Complete", Failed = "Failed"; }

/// <summary>Lets the client that holds a certain key download one content version until a certain time. Without a key, whoever has the ticket may use it: a computer in Windows PE has no certificate yet.</summary>
public sealed record ContentTicket(string Key, string Manifest, DateTimeOffset Expires);
/// <summary>DpId is null for the site server itself.</summary>
public sealed record ContentLocation(string Host, int Port, Guid? DpId);

public static class ActionTypes
{
    public const string Policy = "policy", Inventory = "inventory", Updates = "updates";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(EnrollRequest)), JsonSerializable(typeof(EnrollResponse)), JsonSerializable(typeof(RenewRequest)), JsonSerializable(typeof(RenewResponse))]
[JsonSerializable(typeof(CheckIn)), JsonSerializable(typeof(Policy)), JsonSerializable(typeof(SignedPolicy)), JsonSerializable(typeof(InventoryReport)), JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(ProgramUpdate)), JsonSerializable(typeof(Manifest)), JsonSerializable(typeof(ContentTicket)), JsonSerializable(typeof(DpEnrollRequest)), JsonSerializable(typeof(DpPolicy)), JsonSerializable(typeof(DpCheckIn))]
[JsonSerializable(typeof(OsdAsk)), JsonSerializable(typeof(OsdOffers)), JsonSerializable(typeof(OsdStart)), JsonSerializable(typeof(OsdJob)), JsonSerializable(typeof(OsdProgress)), JsonSerializable(typeof(OsdSecretRequest)), JsonSerializable(typeof(OsdSecret))]
[JsonSerializable(typeof(RecoveryKey)), JsonSerializable(typeof(OsdBegin)), JsonSerializable(typeof(OsdUpload)), JsonSerializable(typeof(OsdCaptured))]
[JsonSerializable(typeof(UpdateReport)), JsonSerializable(typeof(UpdatePolicy))]
[JsonSerializable(typeof(OsdDevices)), JsonSerializable(typeof(OsdDrivers))]
[JsonSerializable(typeof(BootConfig)), JsonSerializable(typeof(PxeQuestion)), JsonSerializable(typeof(PxeAnswer))]
[JsonSerializable(typeof(SoftwareReport)), JsonSerializable(typeof(ContentRequest)), JsonSerializable(typeof(ContentAccess)), JsonSerializable(typeof(SoftwarePolicy))]
public sealed partial class ProtocolJson : JsonSerializerContext;
