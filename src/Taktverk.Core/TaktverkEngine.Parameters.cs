using System.Globalization;
using System.Text.Json;

namespace Taktverk.Core;

public sealed partial class TaktverkEngine
{
    private const string StepSetParameter = "set_parameter";
    private const string StepRestoreParameter = "restore_parameter";

    private IParameterAdapter ParameterAdapter => adapter as IParameterAdapter
        ?? throw new TaktverkException(ErrorCodes.Unsupported, "This adapter cannot change device parameters.");

    /// <summary>How close a value read back must be to count as the value that was written.</summary>
    private static double Tolerance(ParameterPlan p) => Math.Max(1e-6, 1e-4 * (p.Max - p.Min));
    private static bool Same(double a, double b, ParameterPlan p) => Math.Abs(a - b) <= Tolerance(p);
    private static string Show(double value, string? display) =>
        display is { Length: > 0 } ? $"{display} ({value.ToString("0.####", CultureInfo.InvariantCulture)})" : value.ToString("0.####", CultureInfo.InvariantCulture);

    private sealed record ParameterRead(DeviceHit Device, ParameterState Parameter, string TrackName);

    private async Task<ParameterRead> ReadParameterAsync(string setRef, string deviceRef, string parameterRef, CancellationToken ct)
    {
        var map = await ReadMapAsync(Capability.ReadDevices, ct);
        if (Refs.SetOf(map.InstanceId) != setRef)
            throw new TaktverkException(ErrorCodes.SetChanged, "The open set is not the one this reference was issued for. Call map_set again.");
        var hit = FindDevice(map, deviceRef);
        var parameters = await MapAdapter.ReadParametersAsync(hit.Location, ct);
        var id = Refs.ParameterId(parameterRef);
        var parameter = parameters.FirstOrDefault(p => p.Id == id);
        if (parameter is null)
        {
            var details = new List<string> { $"'{hit.Device.Name}' exposes {parameters.Count} parameter(s) right now." };
            if (hit.Device.ClassName.Contains("Plugin", StringComparison.OrdinalIgnoreCase))
                details.Add("It is a plug-in device: if the plug-in is missing or has no configured parameters, only what Live exposes can be controlled. Configure the parameter in Live and call inspect_device again.");
            throw new TaktverkException(ErrorCodes.StaleReference, $"No parameter matches {parameterRef} on '{hit.Device.Name}'. Call inspect_device again.", details);
        }
        return new ParameterRead(hit, parameter, map.Tracks[hit.Track].Name);
    }

    /// <summary>What stops a parameter from being changed by hand right now. Empty means it can be.</summary>
    private static List<string> Blocks(ParameterState p)
    {
        var found = new List<string>();
        if (!p.IsEnabled)
            found.Add($"'{p.Name}' is disabled in Live, usually because a macro or another control owns it.");
        if (p.Automation == "active")
            found.Add($"'{p.Name}' is automated. A manual value would be overridden by the automation or switch it off; change the automation instead.");
        else if (p.Automation != "none")
            found.Add($"'{p.Name}' has automation that is currently overridden. Re-enable or remove the automation in Live first, so the result is unambiguous.");
        return found;
    }

    /// <summary>Plans one parameter change and shows the value before and after. Makes no writes to Live.</summary>
    public async Task<ParameterPreviewResponse> PreviewParameterChangeAsync(string setRef, string deviceRef, string parameterRef, double value, CancellationToken ct = default)
    {
        var info = await adapter.DescribeAsync(ct);
        if (!info.Capabilities.Contains(Capability.WriteParameters))
            throw new TaktverkException(ErrorCodes.Unsupported, $"The {info.Name} adapter does not support '{Capability.WriteParameters}'.");
        var writer = ParameterAdapter;
        var read = await ReadParameterAsync(setRef, deviceRef, parameterRef, ct);
        var p = read.Parameter;

        var blocks = Blocks(p);
        if (blocks.Count > 0)
            throw new TaktverkException(ErrorCodes.Unsupported, "This parameter cannot be changed here. Nothing was written.", blocks);
        if (double.IsNaN(value) || value < p.Min || value > p.Max)
            throw new TaktverkException(ErrorCodes.InvalidArgument,
                $"{value.ToString(CultureInfo.InvariantCulture)} is outside the range of '{p.Name}': {p.Min.ToString(CultureInfo.InvariantCulture)} to {p.Max.ToString(CultureInfo.InvariantCulture)}.");
        if (p.IsQuantized && Math.Abs(value - Math.Round(value)) > 1e-9)
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"'{p.Name}' is stepped; give a whole number between {p.Min:0} and {p.Max:0}.");

        var newDisplay = await writer.DisplayForValueAsync(read.Device.Location, p.Id, value, ct);
        var change = new ParameterPlan(deviceRef, parameterRef, read.Device.Device.Name, p.Name, read.TrackName,
            p.Value, value, p.Min, p.Max, p.Display, newDisplay);
        if (Same(p.Value, value, change))
            throw new TaktverkException(ErrorCodes.InvalidArgument, $"'{p.Name}' already has the value {Show(p.Value, p.Display)}.");

        var planHash = Fingerprint.Hash(JsonSerializer.Serialize(new { setRef, deviceRef, parameterRef, before = p.Value, after = value }), 32);
        var plan = new PlanRecord("plan:" + planHash[..16], planHash, setRef, "", "", 0, "", "parameter_change", 1, 0, -1, [], "",
            PlanKind.Parameter, Parameter: change);
        journal.SavePlan(plan);

        return new ParameterPreviewResponse(
            plan.PlanId, setRef,
            [
                "The same set is still open.",
                $"'{p.Name}' on '{read.Device.Device.Name}' still has the value {Show(p.Value, p.Display)}.",
                "The parameter is enabled and not automated.",
            ],
            deviceRef, read.Device.Device.Name, read.TrackName, read.Device.Path,
            new ParameterDiff(parameterRef, p.Name, p.Value, p.Display, value, newDisplay, p.Min, p.Max, p.IsQuantized,
                $"'{p.Name}' on '{read.Device.Device.Name}' ({read.TrackName}): {Show(p.Value, p.Display)} -> {Show(value, newDisplay)}."),
            [
                $"Set '{p.Name}' to {Show(value, newDisplay)}.",
                "Read the parameter back and compare with the requested value.",
            ],
            0);
    }

    private async Task<OperationResponse> ApplyParameterAsync(PlanRecord plan, string requestId, CancellationToken ct)
    {
        var change = plan.Parameter!;
        using var _ = await LockSetAsync(plan.SetRef, ct);
        if (journal.GetOperation(requestId) is { } existing)
        {
            if (existing.PlanHash != plan.PlanHash)
                throw new TaktverkException(ErrorCodes.RequestIdReused, $"requestId '{requestId}' was already used for another plan ({existing.PlanId}). Use a new requestId.");
            return await ReconcileParameterAsync(existing, plan, true, null, ct);
        }

        var now = DateTime.UtcNow.ToString("O");
        var operation = new OperationRecord(requestId, plan.PlanId, plan.PlanHash, OperationStatus.InProgress,
            [new StepRecord(StepSetParameter, "pending")], null, null, "", now, now);

        ParameterRead read;
        try
        {
            read = await ReadParameterAsync(plan.SetRef, change.DeviceRef, change.ParameterRef, ct);
            var blocks = Blocks(read.Parameter);
            if (blocks.Count > 0) throw new TaktverkException(ErrorCodes.Conflict, blocks[0]);
            if (!Same(read.Parameter.Value, change.OldValue, change))
                throw new TaktverkException(ErrorCodes.Conflict,
                    $"'{change.ParameterName}' was changed since the preview: it is now {Show(read.Parameter.Value, read.Parameter.Display)}.");
        }
        catch (TaktverkException ex) when (ex.Code != ErrorCodes.AdapterUnavailable)
        {
            operation = operation with
            {
                Status = OperationStatus.Conflict,
                Steps = [new StepRecord(StepSetParameter, "skipped")],
                Message = $"Conflict before the write ({ex.Code}): {ex.Message} Nothing was written. Preview again to get a current plan.",
            };
            journal.InsertOperation(operation);
            return RespondParameter(operation, plan, false, "not_applicable", false, null);
        }

        journal.InsertOperation(operation);
        operation = Save(operation with { Steps = [new StepRecord(StepSetParameter, "started")] });
        try { await ParameterAdapter.SetParameterAsync(read.Device.Location, read.Parameter.Id, change.NewValue, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return await ReconcileParameterAsync(operation, plan, false, ex.Message, ct);
        }
        return await ReconcileParameterAsync(operation, plan, false, null, ct);
    }

    private async Task<OperationResponse> ReconcileParameterAsync(OperationRecord operation, PlanRecord plan, bool replayed, string? error, CancellationToken ct)
    {
        var change = plan.Parameter!;
        if (operation.Status == OperationStatus.Conflict)
            return RespondParameter(operation, plan, replayed, "not_applicable", false, null);

        var settled = operation.Status is OperationStatus.Applied or OperationStatus.Restored;
        var wasFailed = operation.Status == OperationStatus.Failed;
        var because = error is null ? "" : $" Adapter error: {error}";
        ParameterState current;
        try { current = (await ReadParameterAsync(plan.SetRef, change.DeviceRef, change.ParameterRef, ct)).Parameter; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var note = $"The parameter could not be read to verify the outcome: {ex.Message}{because} Do not retry blindly; call get_operation once Live responds.";
            return RespondParameter(settled || wasFailed ? operation : Save(operation with { Status = OperationStatus.Unknown, Message = note }),
                plan, replayed, "unverified", false, null, settled || wasFailed ? note : null);
        }

        if (operation.Status == OperationStatus.Restored)
            return RespondParameter(operation, plan, replayed, Same(current.Value, change.OldValue, change) ? "restored" : "modified", false, current);
        if (operation.Status == OperationStatus.Applied)
        {
            var holds = Same(current.Value, operation.AppliedValue ?? change.NewValue, change);
            return RespondParameter(operation, plan, replayed, holds ? "matches_receipt" : "modified", holds && Blocks(current).Count == 0, current);
        }
        if (Same(current.Value, change.NewValue, change))
        {
            return RespondParameter(Save(operation with
            {
                Status = OperationStatus.Applied,
                Steps = [new StepRecord(StepSetParameter, "done")],
                AppliedValue = current.Value,
                Message = $"Verified by reading back: '{change.ParameterName}' on '{change.DeviceName}' is now {Show(current.Value, current.Display)}; it was {Show(change.OldValue, change.OldDisplay)}."
                    + (error is null ? "" : " The adapter reported an error after the write had already taken effect."),
            }), plan, replayed, "matches_receipt", true, current);
        }
        if (wasFailed) return RespondParameter(operation, plan, replayed, "not_applicable", false, current);
        if (Same(current.Value, change.OldValue, change))
        {
            return RespondParameter(Save(operation with
            {
                Status = OperationStatus.Failed,
                Steps = [new StepRecord(StepSetParameter, "failed", error)],
                Message = $"Verified: nothing was written; '{change.ParameterName}' still has its old value.{because} Use a new requestId to try again.",
            }), plan, replayed, "unchanged", false, current);
        }
        return RespondParameter(Save(operation with
        {
            Status = OperationStatus.Unknown,
            Message = $"'{change.ParameterName}' now reads {Show(current.Value, current.Display)}, which is neither the old value nor the requested one. Live may have snapped the value, or something else changed it. It was left as it is.{because}",
        }), plan, replayed, "modified", false, current);
    }

    /// <summary>Sets the old value back, but only while the parameter still holds the value this operation wrote.</summary>
    private async Task<OperationResponse> RestoreParameterAsync(OperationRecord operation, PlanRecord plan, CancellationToken ct)
    {
        var change = plan.Parameter!;
        if (operation.Status != OperationStatus.Restored && operation.Status != OperationStatus.Applied)
            throw new TaktverkException(ErrorCodes.Conflict,
                $"Only an applied operation can be restored; this one is '{operation.Status}'. Call get_operation for details.");

        var read = await ReadParameterAsync(plan.SetRef, change.DeviceRef, change.ParameterRef, ct);
        if (operation.Status == OperationStatus.Restored)
            return RespondParameter(operation, plan, true, Same(read.Parameter.Value, change.OldValue, change) ? "restored" : "modified", false, read.Parameter);

        // An earlier restore that was sent but never confirmed is confirmed by the old value being back.
        var pending = operation.Steps.Any(s => s.Name == StepRestoreParameter && s.Status is "started" or "unknown");
        if (!(pending && Same(read.Parameter.Value, change.OldValue, change)))
        {
            if (!Same(read.Parameter.Value, operation.AppliedValue ?? change.NewValue, change))
                throw new TaktverkException(ErrorCodes.Conflict,
                    $"'{change.ParameterName}' has been changed since the operation (it is now {Show(read.Parameter.Value, read.Parameter.Display)}). It was left untouched.");
            var blocks = Blocks(read.Parameter);
            if (blocks.Count > 0)
                throw new TaktverkException(ErrorCodes.Conflict, $"{blocks[0]} It was left untouched.");

            operation = Save(operation with { Steps = [.. operation.Steps.Where(s => s.Name != StepRestoreParameter), new StepRecord(StepRestoreParameter, "started")] });
            string? error = null;
            try { await ParameterAdapter.SetParameterAsync(read.Device.Location, read.Parameter.Id, change.OldValue, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }

            try { read = await ReadParameterAsync(plan.SetRef, change.DeviceRef, change.ParameterRef, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                operation = Save(operation with
                {
                    Steps = [.. operation.Steps.SkipLast(1), new StepRecord(StepRestoreParameter, "unknown", ex.Message)],
                    Message = $"The restore was sent but the parameter could not be read to verify it: {ex.Message} Call restore_operation again once Live responds.",
                });
                return RespondParameter(operation, plan, false, "unverified", false, null);
            }
            if (!Same(read.Parameter.Value, change.OldValue, change))
            {
                operation = Save(operation with
                {
                    Steps = [.. operation.Steps.SkipLast(1), new StepRecord(StepRestoreParameter, "failed", error)],
                    Message = $"'{change.ParameterName}' still reads {Show(read.Parameter.Value, read.Parameter.Display)}; the restore did not take effect. {error}".Trim(),
                });
                return RespondParameter(operation, plan, false, "matches_receipt", true, read.Parameter);
            }
        }
        operation = Save(operation with
        {
            Status = OperationStatus.Restored,
            Steps = [.. operation.Steps.Where(s => s.Name != StepRestoreParameter), new StepRecord(StepRestoreParameter, "done")],
            Message = $"Verified: '{change.ParameterName}' on '{change.DeviceName}' is back at {Show(read.Parameter.Value, read.Parameter.Display)}.",
        });
        return RespondParameter(operation, plan, false, "restored", false, read.Parameter);
    }

    private static OperationResponse RespondParameter(OperationRecord operation, PlanRecord plan, bool replayed, string currentState,
        bool restoreAvailable, ParameterState? current, string? note = null)
    {
        var change = plan.Parameter!;
        return new OperationResponse(operation.RequestId, operation.PlanId, operation.Status, replayed, operation.Steps, null, null,
            currentState, restoreAvailable, note is null ? operation.Message : $"{operation.Message} {note}".Trim(),
            new ParameterOutcome(change.ParameterRef, change.ParameterName, change.DeviceName, change.OldValue, change.NewValue,
                current?.Value, current?.Display));
    }
}
