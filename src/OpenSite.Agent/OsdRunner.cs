using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenSite.Protocol;

namespace OpenSite.Agent;

/// <summary>Everything needed to go on after a restart. Next is the line to run; Busy means that it was started and has not ended.</summary>
sealed record OsdState(BootConfig Site, string? Address, OsdJob Job, string Secret, Dictionary<string, string> Variables, int Next = 0, bool Busy = false);

[JsonSourceGenerationOptions(WriteIndented = true), JsonSerializable(typeof(OsdState))]
sealed partial class OsdJson : JsonSerializerContext;

/// <summary>A step did not work. The message is for the administrator.</summary>
sealed class StepException(string message) : Exception(message);

/// <summary>Repeat: restart, then run the same step again, for work that continues in the new Windows.</summary>
enum StepEnd { Done, Restart, Repeat }
enum RunEnd { Succeeded, Failed, Restart }

/// <summary>
/// Goes through a task sequence: groups, conditions, variables, errors and restarts. What the steps really do is passed in,
/// so these rules are tested without touching a disk.
/// </summary>
sealed partial class OsdRunner
{
    /// <param name="End">The line after this step and everything inside it.</param>
    public sealed record Line(OsdStep Step, int End, int[] Groups);

    readonly Func<OsdStep, CancellationToken, Task<StepEnd>> _act;
    readonly Func<DetectionRule, CancellationToken, Task<bool>> _detect;
    readonly Action<OsdState> _save;
    readonly Action<int, string> _show;
    readonly Action<string> _log;
    public OsdState State { get; private set; }
    public List<Line> Lines { get; } = [];
    public string? Error { get; private set; }

    /// <param name="save">Must have the state on disk when it returns.</param>
    /// <param name="show">Called with the number of the line that starts and its name.</param>
    public OsdRunner(OsdState state, Func<OsdStep, CancellationToken, Task<StepEnd>> act, Func<DetectionRule, CancellationToken, Task<bool>> detect, Action<OsdState> save, Action<int, string> show, Action<string> log)
    {
        // Names of variables are not case-sensitive, also after they were read back from disk
        State = state with { Variables = new(state.Variables, StringComparer.OrdinalIgnoreCase) };
        (_act, _detect, _save, _show, _log) = (act, detect, save, show, log);
        void Add(OsdStep[] steps, int[] groups)
        {
            foreach (var s in steps.SelectMany(Split))
            {
                var at = Lines.Count;
                Lines.Add(new(s, 0, groups));
                Add(s.Children ?? [], [.. groups, at]);
                Lines[at] = Lines[at] with { End = Lines.Count };
            }
        }
        // One line per application, because each may ask for a restart
        IEnumerable<OsdStep> Split(OsdStep s) => s.Type == StepTypes.App && s.Get("apps").Contains(',') ? s.Get("apps").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(a =>
            s with { Name = $"{s.Name}: {state.Job.Apps.FirstOrDefault(x => x.Id.ToString() == a)?.Name ?? a}", Settings = new(s.Settings!) { ["apps"] = a } }) : [s];
        Add(state.Job.Steps, []);
    }

    [GeneratedRegex("%([A-Za-z_][A-Za-z0-9_]*)%")] private static partial Regex Reference();
    /// <summary>Puts in the values of variables. Unknown names stay, because Windows may know them.</summary>
    public string Expand(string text) => Reference().Replace(text, m => State.Variables.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);
    public string? this[string name] { get => State.Variables.GetValueOrDefault(name); set { if (value is null) State.Variables.Remove(name); else State.Variables[name] = value; } }

    void Save(int next, bool busy) { State = State with { Next = next, Busy = busy }; _save(State); }

    public async Task<RunEnd> Run(CancellationToken stop)
    {
        if (State.Busy)
        {
            // Nobody knows how far the step got, so it counts as failed instead of being repeated
            if (!Fail(State.Next, "The computer restarted unexpectedly during this step.", out var after)) return RunEnd.Failed;
            Save(after, false);
        }
        while (State.Next < Lines.Count)
        {
            stop.ThrowIfCancellationRequested();
            var (i, line) = (State.Next, Lines[State.Next]);
            var step = line.Step;
            if (step.Disabled) { Save(line.End, false); continue; }
            var next = i + 1;
            try
            {
                if (step.Condition is { } c && !await Holds(c, stop)) { _log($"Skipped: {step.Name}. Its condition is not met."); Save(line.End, false); continue; }
                if (step.Type != StepTypes.Group)
                {
                    _show(i, step.Name);
                    _log($"== {step.Name}");
                    Save(i, true);
                    var end = await _act(step, stop);
                    this["LastStepSucceeded"] = "true";
                    if (end != StepEnd.Done) { Save(end == StepEnd.Repeat ? i : i + 1, false); return RunEnd.Restart; }
                }
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                this["LastStepSucceeded"] = "false";
                if (!Fail(i, e is StepException or SiteException ? e.Message : e.GetBaseException().Message, out next)) { _log(e is StepException ? "" : e.ToString()); return RunEnd.Failed; }
            }
            Save(next, false);
        }
        return RunEnd.Succeeded;
    }

    /// <summary>True if the sequence may go on: with the next step, or after the innermost group that continues on errors.</summary>
    bool Fail(int at, string message, out int next)
    {
        var line = Lines[at];
        _log($"Failed: {line.Step.Name}. {message}");
        next = line.End;
        if (line.Step.ContinueOnError) return true;
        foreach (var g in line.Groups.Reverse())
            if (Lines[g].Step.ContinueOnError) { _log($"Leaving the group {Lines[g].Step.Name}, which continues on errors."); next = Lines[g].End; return true; }
        Error = $"{line.Step.Name}: {message}";
        return false;
    }

    async Task<bool> Holds(OsdCondition c, CancellationToken stop)
    {
        switch (c.Kind)
        {
            case "all": foreach (var i in c.Items ?? []) if (!await Holds(i, stop)) return false; return true;
            case "any": foreach (var i in c.Items ?? []) if (await Holds(i, stop)) return true; return false;
            case "none": foreach (var i in c.Items ?? []) if (await Holds(i, stop)) return false; return true;
            case "rule": return await _detect(c.Rule! with { Path = Expand(c.Rule.Path), Value = c.Rule.Value is { } r ? Expand(r) : null }, stop);
            case "variable":
                var have = this[c.Variable!];
                var want = Expand(c.Value ?? "");
                return c.Test switch
                {
                    "exists" => !string.IsNullOrEmpty(have), "missing" => string.IsNullOrEmpty(have), "equals" => string.Equals(have ?? "", want, StringComparison.OrdinalIgnoreCase),
                    "not-equals" => !string.Equals(have ?? "", want, StringComparison.OrdinalIgnoreCase), "version" => Version.TryParse(Full(have), out var a) && Version.TryParse(Full(want), out var b) && a >= b, _ => throw new StepException($"Unknown test \"{c.Test}\".")
                };
            default: throw new StepException($"This agent does not know the condition \"{c.Kind}\".");
        }
        static string Full(string? v) { var p = (v ?? "").Split('.'); return string.Join('.', p.Concat(Enumerable.Repeat("0", 4)).Take(4)); }
    }
}
