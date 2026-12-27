using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSite.Protocol;

// Simulates many agents with the agent's own client code: each has its own key, certificate and connection.
// Only for a test site: it creates devices named LOAD-00001 and so on, and deletes them again.
if (args.Length < 5) { Console.Error.WriteLine("Usage: load <host> <port> <admin> <password> <computers> [minutes]"); return 2; }
var (host, port, count, minutes) = (args[0], int.Parse(args[1]), int.Parse(args[4]), args.Length > 5 ? double.Parse(args[5]) : 2);
using var admin = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, CookieContainer = new() }) { BaseAddress = new($"https://{host}:{port}"), Timeout = TimeSpan.FromMinutes(5) };
admin.DefaultRequestHeaders.Add("X-OpenSite", "1");
(await admin.PostAsJsonAsync("/api/login", new { userName = args[2], password = args[3] })).EnsureSuccessStatusCode();
var command = await (await admin.PostAsJsonAsync("/api/install-commands", new { name = "Load test", validDays = 1, maxUses = (int?)null, allowReplace = false })).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
var token = command.GetProperty("token").GetString()!;
X509Certificate2 ca;
using (var raw = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })) ca = X509CertificateLoader.LoadCertificate(await raw.GetByteArrayAsync($"https://{host}:{port}/mp/authority"));

var times = new ConcurrentDictionary<string, ConcurrentBag<double>>();
var errors = new ConcurrentDictionary<string, int>();
async Task<T?> Timed<T>(string what, Func<Task<T>> work)
{
    var w = Stopwatch.StartNew();
    try { var r = await work(); times.GetOrAdd(what, _ => []).Add(w.Elapsed.TotalMilliseconds); return r; }
    catch (Exception e) { errors.AddOrUpdate($"{what}: {e.GetBaseException().Message}", 1, (_, n) => n + 1); return default; }
}
void Report(string title)
{
    Console.WriteLine($"\n{title}");
    foreach (var (what, bag) in times.OrderBy(t => t.Key))
    {
        var s = bag.Order().ToArray();
        Console.WriteLine($"  {what,-12} {s.Length,7} calls   half within {s[s.Length / 2],6:0} ms   95% within {s[(int)(s.Length * 0.95)],6:0} ms   slowest {s[^1],6:0} ms");
    }
    foreach (var (e, n) in errors) Console.WriteLine($"  ERROR {n} x {e}");
    times.Clear();
}

var json = new InventoryReport(new()
{
    ["system"] = [new JsonObject { ["manufacturer"] = "Contoso", ["model"] = "Load 7" }], ["os"] = [new JsonObject { ["name"] = "Windows 11 Enterprise", ["version"] = "10.0.26100.1", ["build"] = 26100 }],
    ["software"] = new(Enumerable.Range(0, 120).Select(i => (JsonNode)new JsonObject { ["name"] = $"Program {i}", ["publisher"] = "Contoso", ["version"] = $"{i}.2.3" }).ToArray()),
    ["service"] = new(Enumerable.Range(0, 250).Select(i => (JsonNode)new JsonObject { ["name"] = $"svc{i}", ["displayName"] = $"Service {i}", ["status"] = "Running", ["startType"] = "Automatic" }).ToArray()),
});
var agents = new ConcurrentBag<Agent>();
var clock = Stopwatch.StartNew();
await Parallel.ForEachAsync(Enumerable.Range(1, count), new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (n, ct) =>
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var c = new SiteClient(host, port, ca);
    var name = $"LOAD-{n:00000}";
    var r = await Timed("enrol", () => c.Enroll(new(token, new CertificateRequest("CN=load", key, HashAlgorithmName.SHA256).CreateSigningRequest(), new(name, "lab.local", Guid.NewGuid().ToString(), $"SN{n}", "x64"), "99.0.0"), ct));
    if (r is null) return;
    using var bare = X509CertificateLoader.LoadCertificate(r.Certificate);
    using var full = bare.CopyWithPrivateKey(key);
    agents.Add(new(name, r.DeviceId, new SiteClient(host, port, ca, X509CertificateLoader.LoadPkcs12(full.Export(X509ContentType.Pfx), null))));
});
Report($"{agents.Count} agents enrolled in {clock.Elapsed.TotalSeconds:0} s, 32 at a time");

async Task<Policy?> CheckIn(Agent a, params long[] done) => await Timed("check-in", async () => { var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)); return Trust.Open(await a.Client.CheckIn(new(nonce, "99.0.0", a.Name, "lab.local", "LAB\\user", ["10.1.2.3"], done)), ca, a.Id, nonce); });
clock.Restart();
await Parallel.ForEachAsync(agents, new ParallelOptions { MaxDegreeOfParallelism = 100 }, async (a, ct) => { await CheckIn(a); await Timed("inventory", async () => { await a.Client.SendInventory(json, ct); return true; }); });
Report($"All sent their inventory in {clock.Elapsed.TotalSeconds:0} s, 100 at a time");

// Everyone is connected and waiting, as in daily use. An administrator wakes them all, and the console keeps reading its lists.
using var stop = new CancellationTokenSource();
var answered = new ConcurrentDictionary<Guid, byte>();
var loops = agents.Select(a => Task.Run(async () =>
{
    while (!stop.IsCancellationRequested)
        try
        {
            if (!await a.Client.Wait(stop.Token)) continue;
            if (await CheckIn(a) is { Actions.Length: > 0 } p) { await CheckIn(a, p.Actions.Select(x => x.Id).ToArray()); answered[a.Id] = 1; }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (!stop.IsCancellationRequested) { errors.AddOrUpdate("wait: " + e.GetBaseException().Message, 1, (_, n) => n + 1); await Task.Delay(2000); }
})).ToArray();
await Task.Delay(5000);
var devices = (await admin.GetFromJsonAsync<JsonElement>("/api/devices")).EnumerateArray().Where(d => d.GetProperty("name").GetString()!.StartsWith("LOAD-")).Select(d => d.GetProperty("id").GetInt32()).ToArray();
var rounds = new List<double>();
for (var until = DateTime.UtcNow.AddMinutes(minutes); DateTime.UtcNow < until;)
{
    answered.Clear();
    clock.Restart();
    (await admin.PostAsJsonAsync("/api/devices/actions", new { ids = devices, type = "policy" })).EnsureSuccessStatusCode();
    while (answered.Count < agents.Count && clock.Elapsed < TimeSpan.FromMinutes(2)) await Task.Delay(50);
    rounds.Add(clock.Elapsed.TotalSeconds);
    if (answered.Count < agents.Count) errors.AddOrUpdate("not all agents answered", 1, (_, n) => n + 1);
    foreach (var list in new[] { "devices", "collections", "deployments" }) await Timed("list " + list[..4], () => admin.GetStringAsync("/api/" + list));
    await Task.Delay(5000);
}
Report($"{agents.Count} agents connected at once. \"Check policy\" on all of them, {rounds.Count} times: all had answered after {rounds.Average():0.0} s on average, {rounds.Max():0.0} s at most");
clock.Restart();
await Timed("evaluate", async () => (await admin.PostAsync("/api/collections/update-membership", null)).EnsureSuccessStatusCode());
Report("All collections evaluated");
stop.Cancel();
await Task.WhenAll(loops);
foreach (var part in devices.Chunk(1000)) (await admin.PostAsJsonAsync("/api/devices/delete", new { ids = part })).EnsureSuccessStatusCode();
await admin.DeleteAsync($"/api/install-commands/{command.GetProperty("id").GetInt32()}");
return errors.IsEmpty ? 0 : 1;

sealed record Agent(string Name, Guid Id, SiteClient Client);
