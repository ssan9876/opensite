using Dapper;
using Npgsql;
using OpenSite.Protocol;
using OpenSite.Server.Api;

namespace OpenSite.Server;

/// <summary>Offers this server's own version of the agent and the distribution point to machines that have an older one.</summary>
public static class Upgrades
{
    static readonly string[] Agents = ["opensite-agent-x64.exe", "opensite-agent-arm64.exe"], Points = ["opensite-dp-win-x64.exe", "opensite-dp-win-arm64.exe", "opensite-dp-linux-x64", "opensite-dp-linux-arm64"];
    static string Mine { get; } = typeof(Upgrades).Assembly.GetName().Version!.ToString(3);

    public static SignedPolicy? Offer(string kind, string? version, Pki pki)
    {
        if (!ProgramUpgrade.Newer(Mine, version)) return null;
        var files = (kind == "agent" ? Agents : Points).Select(n => (Name: n, Hash: AgentPackages.FileHash(n))).Where(f => f.Hash is not null).Select(f => new ProgramFile(f.Name, f.Hash!)).ToArray();
        return files.Length == 0 ? null : Trust.SignUpdate(new(kind, Mine, files), pki.SigningCertificate);
    }

    /// <summary>Only for members of the chosen collection. Many computers spread the download over two hours.</summary>
    public static async Task<(SignedPolicy? Offer, int Within)> Agent(NpgsqlConnection db, int device, string version, Pki pki)
    {
        if (!ProgramUpgrade.Newer(Mine, version)) return (null, 0);
        var old = await db.ExecuteScalarAsync<int?>("select (select count(*) from collection_member o join device d on d.id = o.device_id where o.collection_id = s.upgrade_collection and d.agent_version not in ('', @Mine)) from client_settings s join collection_member m on m.collection_id = s.upgrade_collection and m.device_id = @device", new { device, Mine });
        return old is null ? (null, 0) : (Offer("agent", version, pki), old > 20 ? 120 : 0);
    }

    /// <summary>Keeps the last problem and tells about it once.</summary>
    public static async Task Report(NpgsqlConnection db, CurrentDevice who, string table, string? problem)
    {
        var text = Inventory.Text(problem, 500);
        if (await db.ExecuteAsync($"update {table} set upgrade_error = @text where id = @Id and upgrade_error <> @text", new { who.Id, text }) > 0 && text.Length > 0)
            await Database.Status(db, "Warning", table == "device" ? "Management point" : "Distribution manager", $"{who.Name} could not be upgraded. {text}");
    }
}
