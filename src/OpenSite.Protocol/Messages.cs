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
public sealed record CheckIn(string Nonce, string AgentVersion, string Name, string? Domain, string? User, string[] Addresses, long[] Completed);
public sealed record AgentAction(long Id, string Type);
public sealed record Policy(Guid DeviceId, string Nonce, int CheckInMinutes, int InventoryHours, AgentAction[] Actions);
public sealed record SignedPolicy(byte[] Payload, byte[] Signature, byte[] Certificate);

/// <summary>Inventory class name to rows; each row is an object of simple values.</summary>
public sealed record InventoryReport(Dictionary<string, JsonArray> Classes);
public sealed record ErrorResponse(string? Error);

public static class ActionTypes
{
    public const string Policy = "policy", Inventory = "inventory";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(EnrollRequest)), JsonSerializable(typeof(EnrollResponse)), JsonSerializable(typeof(RenewRequest)), JsonSerializable(typeof(RenewResponse))]
[JsonSerializable(typeof(CheckIn)), JsonSerializable(typeof(Policy)), JsonSerializable(typeof(SignedPolicy)), JsonSerializable(typeof(InventoryReport)), JsonSerializable(typeof(ErrorResponse))]
public sealed partial class ProtocolJson : JsonSerializerContext;
