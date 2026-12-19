using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace IPhoneMirror.App.Services;

internal sealed record SavedWorkflow(Guid Id, string Name, WorkflowPlan Plan, bool ConfirmTaps, string Hotkey, string[] Targets)
{
    internal bool SameRevision(SavedWorkflow? other) =>
        other != null && Id == other.Id && Name == other.Name && Hotkey == other.Hotkey && ConfirmTaps == other.ConfirmTaps &&
        Targets.SequenceEqual(other.Targets) && Plan.Steps.SequenceEqual(other.Plan.Steps) &&
        Plan == (other.Plan with { Steps = Plan.Steps });

    internal bool Valid => Id != Guid.Empty && Name is { Length: >= 1 and <= 80 } && !string.IsNullOrWhiteSpace(Name) &&
        !Name.Any(char.IsControl) && Plan is { Valid: true } && Hotkey is { Length: <= 50 } &&
        (Hotkey.Length == 0 || WorkflowStep.ParseKeys(Hotkey, true) is not null) &&
        Targets is { Length: <= 32 } && Targets.All(id => id is { Length: >= 1 and <= 512 } && !id.Any(char.IsControl)) &&
        Targets.Distinct(StringComparer.OrdinalIgnoreCase).Count() == Targets.Length;
}

internal sealed class WorkflowLibrary(string? path = null)
{
    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "iPhoneMirror", "workflows.json"));
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal SavedWorkflow[] Load()
    {
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 32 * 1024 * 1024) throw new InvalidDataException();
            var list = JsonSerializer.Deserialize<SavedWorkflow[]>(file) ?? throw new InvalidDataException();
            if (list.Length > 100 || list.Any(item => item is not { Valid: true }) ||
                list.Select(item => item.Id).Distinct().Count() != list.Length) throw new InvalidDataException();
            return list;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal void Save(SavedWorkflow workflow)
    {
        if (!workflow.Valid) throw new InvalidDataException();
        Update(items =>
        {
            var remaining = items.Where(item => item.Id != workflow.Id).ToArray();
            if (remaining.Length >= 100 ||
                remaining.Any(item => string.Equals(item.Name, workflow.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(Localization.LocalizationService.Get("FlowLibraryNameConflict"));
            SavedWorkflow[] updated = [.. remaining, workflow];
            foreach (var item in updated) Expand(item.Plan, item.ConfirmTaps, item.Id, updated);
            return updated;
        });
    }

    internal void Delete(Guid id) => Update(items =>
    {
        if (items.Any(item => item.Id != id && item.Plan.Steps.Any(step =>
            step.Action == WorkflowAction.Call && Guid.Parse(step.Value) == id)))
            throw new InvalidOperationException(Localization.LocalizationService.Get("FlowDeleteReferenced"));
        return items.Where(item => item.Id != id).ToArray();
    });

    private void Update(Func<SavedWorkflow[], SavedWorkflow[]> change)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        using var mutex = new Mutex(false, @"Local\Mirract.Workflows." + hash);
        try { if (!mutex.WaitOne(TimeSpan.FromSeconds(3))) throw new IOException(); }
        catch (AbandonedMutexException) { }
        try
        {
            var updated = change(Load());
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(updated, JsonOptions));
                File.Move(temporary, _path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        finally { mutex.ReleaseMutex(); }
    }

    internal static List<WorkflowRunStep> Expand(WorkflowPlan root, bool confirmTaps, Guid? rootId,
        IReadOnlyList<SavedWorkflow> library)
    {
        var active = new HashSet<Guid>();
        if (rootId is Guid id) active.Add(id);
        var steps = new List<WorkflowRunStep>();
        Add(root, confirmTaps, true);
        if (steps.Take(steps.Count - 1).Any(item => item.Step.EndsConnection))
            throw new InvalidOperationException(Localization.LocalizationService.Get("FlowPowerLast"));
        return steps;

        void Add(WorkflowPlan plan, bool confirm, bool primary)
        {
            for (int i = 0; i < plan.Steps.Length; i++)
            {
                var step = plan.Steps[i];
                if (step.Action != WorkflowAction.Call)
                {
                    if (steps.Count == 300) throw new InvalidOperationException(Localization.LocalizationService.Get("FlowCallLimit"));
                    steps.Add(new(step, plan, step.Action == WorkflowAction.TextTap ||
                        confirm && step.Action == WorkflowAction.Text, primary ? i : null));
                    continue;
                }
                var callId = Guid.Parse(step.Value);
                var called = library.FirstOrDefault(item => item.Id == callId) ??
                    throw new InvalidOperationException(Localization.LocalizationService.Get("FlowCallMissing"));
                if (!active.Add(callId))
                    throw new InvalidOperationException(Localization.LocalizationService.Get("FlowCallCycle"));
                if (active.Count > 15)
                    throw new InvalidOperationException(Localization.LocalizationService.Get("FlowCallLimit"));
                Add(called.Plan, called.ConfirmTaps, false);
                active.Remove(callId);
            }
        }
    }
}

internal sealed record WorkflowRunStep(WorkflowStep Step, WorkflowPlan Plan, bool ConfirmTap, int? Row)
{
    internal bool NeedsFrame => Step.IsRecognition || Step.Touch || Step.Pinch;
    internal bool NeedsTouch => Step.Touch || ConfirmTap;
}
