using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenSite.Agent;

sealed record CenterRequest(string? Command, int Id);
sealed record CenterAnswer(string Site, SoftwareItem[] Items, string? Error);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web), JsonSerializable(typeof(CenterRequest)), JsonSerializable(typeof(CenterAnswer))]
sealed partial class CenterJson : JsonSerializerContext;

/// <summary>
/// Answers Software Center, which runs as the signed-in user. One line of JSON in, one line out. Users can only see what is deployed
/// to this computer and start what an administrator made available; they never choose a command or a file.
/// </summary>
static class CenterPipe
{
    public static string Name => Environment.GetEnvironmentVariable("OPENSITE_AGENT_PIPE") ?? "OpenSiteAgent";

    public static async Task Run(SoftwareEngine engine, UpdateEngine updates, string site, CancellationToken stop)
    {
        var security = new PipeSecurity();
        void Rule(WellKnownSidType who, PipeAccessRights what, AccessControlType type) => security.AddAccessRule(new(new SecurityIdentifier(who, null), what, type));
        Rule(WellKnownSidType.NetworkSid, PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(WellKnownSidType.InteractiveSid, PipeAccessRights.ReadWrite, AccessControlType.Allow);
        Rule(WellKnownSidType.LocalSystemSid, PipeAccessRights.FullControl, AccessControlType.Allow);
        using (var me = WindowsIdentity.GetCurrent()) security.AddAccessRule(new(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        var first = true;
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                // The first instance must be ours, so no other program can pose as the agent
                pipe = NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0), 0, 0, security);
                first = false;
                await pipe.WaitForConnectionAsync(stop);
                _ = Answer(pipe, engine, updates, site, stop);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                pipe?.Dispose();
                Log.Write("Software Center cannot connect: " + e.Message);
                try { await Task.Delay(TimeSpan.FromMinutes(1), stop); } catch (OperationCanceledException) { }
            }
            catch (OperationCanceledException) { pipe?.Dispose(); }
        }
    }

    static async Task Answer(NamedPipeServerStream pipe, SoftwareEngine engine, UpdateEngine updates, string site, CancellationToken stop)
    {
        await using var _ = pipe;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var data = new byte[4096];
            var n = 0;
            for (int got; n < data.Length && (got = await pipe.ReadAsync(data.AsMemory(n), limit.Token)) > 0;) { n += got; if (data.AsSpan(0, n).Contains((byte)'\n')) break; }
            string? error = null;
            switch (JsonSerializer.Deserialize(data.AsSpan(0, n), CenterJson.Default.CenterRequest))
            {
                case { Command: "list" }: break;
                case { Command: "install", Id: UpdateEngine.ItemId }: error = updates.Request(); break;
                case { Command: "install" } r: error = engine.Request(r.Id, false); break;
                case { Command: "uninstall" } r: error = engine.Request(r.Id, true); break;
                default: error = "This request is not known."; break;
            }
            await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new CenterAnswer(site, [.. updates.View(), .. engine.View()], error), CenterJson.Default.CenterAnswer), limit.Token);
            await pipe.WriteAsync("\n"u8.ToArray(), limit.Token);
            pipe.WaitForPipeDrain();
        }
        catch (Exception e) when (e is IOException or JsonException or OperationCanceledException) { }
    }
}
