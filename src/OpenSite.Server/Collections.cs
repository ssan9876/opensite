using System.Threading.Channels;
using Dapper;
using Npgsql;

namespace OpenSite.Server;

/// <summary>
/// Changing who is in a collection can have the same effect as deploying to it, or as removing its protection. This compares membership before and after a change
/// made by an administrator, in the same transaction, and asks for the same permission and the same limit.
/// </summary>
public sealed class Exposure
{
    const string Targets = """
        select m.collection_id, m.device_id from collection_member m where exists (select 1 from deployment d join task_sequence t on t.id = d.sequence_id where d.collection_id = m.collection_id and d.enabled and d.required and (t.erases or t.captures))
            and not exists (select 1 from collection_member x join collection p on p.id = x.collection_id and p.protected where x.device_id = m.device_id)
        """, Protected = "select distinct m.device_id from collection_member m join collection c on c.id = m.collection_id and c.protected";
    HashSet<(int Collection, int Device)> _targets = [];
    HashSet<int> _protected = [];

    /// <summary>Called with the lock held, before the change.</summary>
    public static async Task<Exposure> Look(NpgsqlConnection db, NpgsqlTransaction tx)
    {
        if (await db.ExecuteScalarAsync<bool>("select exists (select 1 from collection where protected) or exists (select 1 from deployment where sequence_id is not null and required and enabled)", transaction: tx)) await CollectionEvaluator.Run(db, tx); // what changed by itself is not this change
        return new() { _targets = (await db.QueryAsync<(int, int)>(Targets, transaction: tx)).ToHashSet(), _protected = (await db.QueryAsync<int>(Protected, transaction: tx)).ToHashSet() };
    }

    /// <summary>Why the change is not allowed, or null. The caller has evaluated the collections again.</summary>
    public async Task<(int Status, string Text)?> Problem(NpgsqlConnection db, NpgsqlTransaction tx, bool mayDeploy, bool limited)
    {
        var still = (await db.QueryAsync<int>(Protected, transaction: tx)).ToHashSet();
        if (_protected.Any(d => !still.Contains(d)) && (!mayDeploy || limited)) return (403, "This would remove computers from a collection that is protected from operating system deployment. " + (limited ? "Your account is limited to certain collections." : "That needs the permission to deploy operating systems."));
        var now = (await db.QueryAsync<(int Collection, int Device)>(Targets, transaction: tx)).ToList();
        var added = now.Where(t => !_targets.Contains(t)).ToList();
        if (added.Count == 0) return null;
        if (!mayDeploy) return (403, $"A required task sequence that erases or captures computers is deployed here. Adding {(added.Count == 1 ? "a computer" : $"{added.Count} computers")} needs the permission to deploy operating systems.");
        var max = await db.ExecuteScalarAsync<int>("select max_required from osd_settings", transaction: tx);
        var most = added.Select(t => t.Collection).Distinct().Max(c => now.Count(t => t.Collection == c));
        return most > max ? (400, $"A required task sequence would then erase or capture {most} computers. The site allows at most {max}. Switch off the deployment, or change the limit in the deployment settings.") : null;
    }
}

/// <summary>Keeps collection membership up to date: soon after inventory arrives, and every five minutes for rules that depend on time.</summary>
public sealed class CollectionEvaluator(Database data, ILogger<CollectionEvaluator> log) : BackgroundService
{
    const long Lock = 0x4F53434F4C;
    readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public void Signal() => _signal.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await data.Upgraded.WaitAsync(stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                try { await _signal.Reader.ReadAsync(limit.Token); await Task.Delay(3000, stop); } // gathers a burst of reports into one run
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                if (!data.IsConfigured) continue;
                await using var db = await data.Open(stop);
                await Run(db);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { log.LogError(e, "Collection update failed; will retry"); }
        }
    }

    public static Task Hold(NpgsqlConnection db, NpgsqlTransaction tx) => db.ExecuteAsync($"select pg_advisory_xact_lock({Lock})", transaction: tx);

    public static async Task Run(NpgsqlConnection db)
    {
        await using var tx = await db.BeginTransactionAsync();
        await Hold(db, tx);
        await Run(db, tx);
        await tx.CommitAsync();
    }

    /// <summary>Evaluates every collection, each one after those it depends on. The caller holds the lock.</summary>
    public static async Task Run(NpgsqlConnection db, NpgsqlTransaction tx)
    {
        var queries = (await db.QueryAsync<(int Collection, string Query)>("select collection_id, query::text from collection_rule where kind = 'query' order by id", transaction: tx)).ToLookup(q => q.Collection, q => q.Query);
        var people = (await db.QueryAsync<int>("select id from collection where users", transaction: tx)).ToHashSet();
        foreach (var id in Order(await Links(db, tx)))
        {
            var users = people.Contains(id);
            var (members, key, everything) = users ? ("collection_user", "user_id", "directory_user") : ("collection_member", "device_id", "device");
            await tx.SaveAsync("one");
            try
            {
                var p = new DynamicParameters(new { id });
                var n = 0;
                var rules = string.Concat(queries[id].Select(q => " union " + DeviceQuery.Parse(q).ToSql(p, $"q{n++}_", users)));
                await db.ExecuteAsync($"""
                    with want as materialized (
                        (select {key} as id from collection_rule where collection_id = @id and kind = 'direct'
                         union select m.{key} from {members} m join collection_rule r on r.other_id = m.collection_id where r.collection_id = @id and r.kind = 'include'
                         union select d.id from {everything} d where (select built_in and not unknown from collection where id = @id)
                         {rules})
                        except select m.{key} from {members} m join collection_rule r on r.other_id = m.collection_id where r.collection_id = @id and r.kind = 'exclude'
                    ), allowed as materialized (
                        select w.id from want w join collection c on c.id = @id where c.limiting_id is null or exists (select 1 from {members} l where l.collection_id = c.limiting_id and l.{key} = w.id)
                    ), gone as (
                        delete from {members} m where m.collection_id = @id and not exists (select 1 from allowed a where a.id = m.{key}) returning 1
                    ), added as (
                        insert into {members} (collection_id, {key}) select @id, a.id from allowed a where not exists (select 1 from {members} m where m.collection_id = @id and m.{key} = a.id) returning 1
                    )
                    update collection set evaluated_at = now(), last_error = '', changed_at = case when exists (select 1 from gone) or exists (select 1 from added) then now() else changed_at end where id = @id
                    """, p, tx);
            }
            catch (Exception e) when (e is QueryException or PostgresException)
            {
                // Keep the previous members: emptying or guessing could change what gets deployed where
                await tx.RollbackAsync("one");
                await db.ExecuteAsync("update collection set last_error = @error where id = @id", new { id, error = e.Message }, tx);
            }
        }
    }

    /// <summary>Which collections each collection needs first.</summary>
    public static async Task<Dictionary<int, int[]>> Links(NpgsqlConnection db, NpgsqlTransaction tx) =>
        (await db.QueryAsync<(int Id, int[] Needs)>("""
            select c.id, array(select c.limiting_id where c.limiting_id is not null union select r.other_id from collection_rule r where r.collection_id = c.id and r.other_id is not null) from collection c order by c.id
            """, transaction: tx)).ToDictionary(x => x.Id, x => x.Needs);

    /// <summary>Dependencies first. Throws if a collection depends on itself, directly or through others.</summary>
    public static List<int> Order(Dictionary<int, int[]> links)
    {
        var done = new List<int>();
        var state = new Dictionary<int, bool>(); // false: being visited, true: finished
        void Visit(int id)
        {
            if (state.TryGetValue(id, out var finished)) { if (!finished) throw new QueryException("The collections would depend on each other in a circle."); return; }
            state[id] = false;
            foreach (var n in links[id]) Visit(n);
            state[id] = true;
            done.Add(id);
        }
        foreach (var id in links.Keys) Visit(id);
        return done;
    }
}
