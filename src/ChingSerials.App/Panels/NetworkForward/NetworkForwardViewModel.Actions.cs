using System.Text.Json;
using System.Text.Json.Serialization;
using ChingSerials.App.Shell;
using ChingSerials.Core.Forwarding;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.NetworkForward;

/// <summary>Commands, dialogs, store mutations, and engine transitions for the forwarding panel.</summary>
public sealed partial class NetworkForwardViewModel
{
    private static readonly JsonSerializerOptions _importJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    [RelayCommand]
    public Task AddRuleAsync() => ShowEditDialogAsync(existing: null);

    [RelayCommand]
    public Task EditRuleAsync(ForwardRuleListItem? item) =>
        item is null ? Task.CompletedTask : ShowEditDialogAsync(item.Rule);

    [RelayCommand]
    public Task ToggleRuleAsync(ForwardRuleListItem? item)
    {
        if (item is null)
        {
            return Task.CompletedTask;
        }

        return RunEngineActionAsync(() => item.IsRunning
            ? _workspace.StopForwardingAsync(item.Rule.Id)
            : _workspace.StartForwardingAsync(item.Rule));
    }

    [RelayCommand]
    public Task StartAllOrStopAllAsync() => RunEngineActionAsync(() => IsAnyRunning
        ? _workspace.StopForwardingAsync()
        : _workspace.StartAllForwardingAsync(_store.GetAll()));

    [RelayCommand]
    public async Task DuplicateRuleAsync(ForwardRuleListItem? item)
    {
        if (item is null)
        {
            return;
        }

        var currentCount = _store.GetAll().Count;
        if (currentCount >= ForwardingLimits.MaxRulesPerSession)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.Format("Forward_Error_RuleLimit", ForwardingLimits.MaxRulesPerSession),
                InfoBarSeverity.Warning));
            return;
        }

        var suffix = _localization.GetString("Forward_CopySuffix");
        var duplicate = item.Rule with
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = $"{item.Rule.Name} {suffix}".Trim(),
            Order = currentCount,
        };

        if (ForwardRuleValidator.IsLanExposed(duplicate))
        {
            var confirm = new ContentDialog
            {
                Title = _localization.GetString("Forward_LanConfirmTitle"),
                Content = _localization.GetString("Forward_LanDuplicateConfirmMessage"),
                PrimaryButtonText = _localization.GetString("Forward_SaveAnyway"),
                CloseButtonText = _localization.GetString("Dialog_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await _dialogService.ShowContentDialogAsync(confirm) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        await SaveStoreAsync(() => _store.UpsertAsync(duplicate));
    }

    [RelayCommand]
    public Task MoveRuleUpAsync(ForwardRuleListItem? item) => MoveRuleByOffsetAsync(item, -1);

    [RelayCommand]
    public Task MoveRuleDownAsync(ForwardRuleListItem? item) => MoveRuleByOffsetAsync(item, 1);

    [RelayCommand]
    public Task DeleteRuleAsync(ForwardRuleListItem? item)
    {
        if (item is null)
        {
            return Task.CompletedTask;
        }

        return RunEngineActionAsync(async () =>
        {
            // Delete from store first so a concurrent Start All can never resurrect a removed rule,
            // then tear down the socket and clear any active or faulted runtime snapshot.
            await _store.DeleteAsync(item.Rule.Id);
            await _workspace.StopForwardingAsync(item.Rule.Id);
        });
    }

    public async Task ReorderRulesAsync(IReadOnlyList<string> orderedIds)
    {
        if (orderedIds.Count == 0)
        {
            return;
        }

        var current = _store.GetAll();
        if (current.Count == orderedIds.Count)
        {
            var unchanged = true;
            for (var i = 0; i < current.Count; i++)
            {
                if (!current[i].Id.Equals(orderedIds[i], StringComparison.OrdinalIgnoreCase))
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                return;
            }
        }

        await SaveStoreAsync(() => _store.ReorderAsync(orderedIds));
    }

    [RelayCommand]
    public async Task ImportRulesAsync()
    {
        var currentCount = _store.GetAll().Count;
        var remainingSlots = ForwardingLimits.MaxRulesPerSession - currentCount;
        if (remainingSlots <= 0)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.Format("Forward_Error_RuleLimit", ForwardingLimits.MaxRulesPerSession),
                InfoBarSeverity.Warning));
            return;
        }

        var path = await _dialogService.PickOpenFileAsync((string[])[".json"]);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        List<ForwardRule> validRules;
        int skippedInvalid;
        try
        {
            var json = await File.ReadAllTextAsync(path);
            var parsed = ParseImportJson(json)
                ?? throw new StorageException(
                    StorageErrorKind.InvalidFormat,
                    "Imported file did not contain a valid forwarding rule array.",
                    path);

            validRules = new List<ForwardRule>(parsed.Count);
            skippedInvalid = 0;
            foreach (var raw in parsed)
            {
                if (raw is null)
                {
                    skippedInvalid++;
                    continue;
                }

                var normalized = NormalizeForPreview(raw);
                if (ForwardRuleValidator.Validate(normalized).IsValid)
                {
                    validRules.Add(normalized);
                }
                else
                {
                    skippedInvalid++;
                }
            }
        }
        catch (JsonException ex)
        {
            ShowStorageError(new StorageException(
                StorageErrorKind.InvalidFormat,
                $"Invalid forwarding rules JSON: {ex.Message}",
                path,
                ex));
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            ShowStorageError(new StorageException(StorageErrorKind.AccessDenied, ex.Message, path, ex));
            return;
        }
        catch (IOException ex)
        {
            ShowStorageError(new StorageException(StorageErrorKind.IoFailure, ex.Message, path, ex));
            return;
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
            return;
        }

        if (validRules.Count == 0)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Forward_ImportNoValidRules"),
                InfoBarSeverity.Warning));
            return;
        }

        var toImport = validRules.Count > remainingSlots
            ? validRules.GetRange(0, remainingSlots)
            : validRules;
        var skippedOverLimit = validRules.Count - toImport.Count;

        var lanExposedCount = toImport.Count(ForwardRuleValidator.IsLanExposed);
        if (lanExposedCount > 0)
        {
            var confirm = new ContentDialog
            {
                Title = _localization.GetString("Forward_LanConfirmTitle"),
                Content = _localization.Format("Forward_LanImportConfirmFormat", lanExposedCount),
                PrimaryButtonText = _localization.GetString("Forward_SaveAnyway"),
                CloseButtonText = _localization.GetString("Dialog_Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await _dialogService.ShowContentDialogAsync(confirm) != ContentDialogResult.Primary)
            {
                return;
            }
        }

        try
        {
            int count;
            if (skippedInvalid == 0 && skippedOverLimit == 0)
            {
                count = await _store.ImportAsync(path, merge: true);
            }
            else
            {
                var tempPath = Path.Combine(
                    Path.GetTempPath(),
                    $"cs-forward-import-{Guid.NewGuid():N}.json");
                try
                {
                    await File.WriteAllTextAsync(
                        tempPath,
                        JsonSerializer.Serialize(toImport, _importJsonOptions));
                    count = await _store.ImportAsync(tempPath, merge: true);
                }
                finally
                {
                    TryDeleteTempFile(tempPath);
                }
            }

            NotifyImportResult(count, skippedInvalid, skippedOverLimit);
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    [RelayCommand]
    public async Task ExportRulesAsync()
    {
        if (!HasRules)
        {
            return;
        }

        var choices = new Dictionary<string, IList<string>>(StringComparer.Ordinal)
        {
            [_localization.GetString("Forward_ExportFileTypeLabel")] = [".json"],
        };
        var path = await _dialogService.PickSaveFileAsync("forward-rules", choices);
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _store.ExportAsync(path);
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.Format("Forward_ExportSuccessFormat", Rules.Count),
                InfoBarSeverity.Success));
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
        }
    }

    private async Task<bool> RunEngineActionAsync(Func<Task> action)
    {
        if (IsTransitioning)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Forward_Error_BusyTransitioning"),
                InfoBarSeverity.Warning));
            return false;
        }

        IsTransitioning = true;
        try
        {
            await action();
            return true;
        }
        catch (ForwardRuleValidationException ex)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                FormatError(_localization, ex.ErrorKey),
                InfoBarSeverity.Error));
            return false;
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
            return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_ErrorTitle"),
                _localization.GetString("Forward_ErrorGeneric"),
                InfoBarSeverity.Error));
            return false;
        }
        finally
        {
            IsTransitioning = false;
        }
    }

    private async Task<bool> SaveStoreAsync(Func<Task> storeAction)
    {
        try
        {
            await storeAction();
            return true;
        }
        catch (StorageException ex)
        {
            ShowStorageError(ex);
            return false;
        }
    }

    private async Task MoveRuleByOffsetAsync(ForwardRuleListItem? item, int offset)
    {
        if (item is null)
        {
            return;
        }

        var all = _store.GetAll();
        var ids = new List<string>(all.Count);
        var currentIndex = -1;

        for (var i = 0; i < all.Count; i++)
        {
            ids.Add(all[i].Id);
            if (all[i].Id.Equals(item.Rule.Id, StringComparison.OrdinalIgnoreCase))
            {
                currentIndex = i;
            }
        }

        var targetIndex = currentIndex + offset;
        if (currentIndex < 0 || targetIndex < 0 || targetIndex >= ids.Count)
        {
            return;
        }

        (ids[currentIndex], ids[targetIndex]) = (ids[targetIndex], ids[currentIndex]);
        await SaveStoreAsync(() => _store.ReorderAsync(ids));
    }

    private async Task ShowEditDialogAsync(ForwardRule? existing)
    {
        var dialog = new ForwardRuleEditDialog(existing, _localization);
        var result = await _dialogService.ShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is not { } rule)
        {
            return;
        }

        if (existing is null)
        {
            var currentCount = _store.GetAll().Count;
            if (currentCount >= ForwardingLimits.MaxRulesPerSession)
            {
                _messenger.Send(new ShowBannerMessage(
                    _localization.GetString("Banner_WarningTitle"),
                    _localization.Format("Forward_Error_RuleLimit", ForwardingLimits.MaxRulesPerSession),
                    InfoBarSeverity.Warning));
                return;
            }

            rule = rule with { Order = currentCount };
        }

        var runtimeState = TryGetRuntimeState(rule.Id);
        var wasRunning = runtimeState is ForwardRuleState.Listening
            or ForwardRuleState.Connecting
            or ForwardRuleState.Connected;
        var wasFaulted = runtimeState == ForwardRuleState.Faulted;

        if (wasRunning && !IsTransitioning)
        {
            await RunEngineActionAsync(async () =>
            {
                await _workspace.StopForwardingAsync(rule.Id);
                await _store.UpsertAsync(rule);
                await _workspace.StartForwardingAsync(rule);
            });
            return;
        }

        if (!await SaveStoreAsync(() => _store.UpsertAsync(rule)))
        {
            return;
        }

        if (wasRunning)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.GetString("Forward_EditSavedPendingRestart"),
                InfoBarSeverity.Warning));
        }
        else if (wasFaulted)
        {
            await _workspace.StopForwardingAsync(rule.Id);
        }
    }

    private ForwardRuleState TryGetRuntimeState(string ruleId)
    {
        foreach (var snapshot in _workspace.Forwarder.Snapshots)
        {
            if (snapshot.RuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase))
            {
                return snapshot.State;
            }
        }

        return ForwardRuleState.Stopped;
    }

    private void NotifyImportResult(int count, int skippedInvalid, int skippedOverLimit)
    {
        if (skippedInvalid > 0 && skippedOverLimit > 0)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.Format(
                    "Forward_ImportInvalidAndTruncatedFormat",
                    count,
                    skippedInvalid,
                    skippedOverLimit,
                    ForwardingLimits.MaxRulesPerSession),
                InfoBarSeverity.Warning));
            return;
        }

        if (skippedOverLimit > 0)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.Format(
                    "Forward_ImportTruncatedFormat",
                    count,
                    skippedOverLimit,
                    ForwardingLimits.MaxRulesPerSession),
                InfoBarSeverity.Warning));
            return;
        }

        if (skippedInvalid > 0)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_WarningTitle"),
                _localization.Format("Forward_ImportInvalidSkippedFormat", count, skippedInvalid),
                InfoBarSeverity.Warning));
            return;
        }

        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_InfoTitle"),
            _localization.Format("Forward_ImportSuccessFormat", count),
            InfoBarSeverity.Success));
    }

    private void ShowStorageError(StorageException ex) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            ErrorMessageMapper.FormatStorageError(_localization, ex.Kind, ex.Message, ex.FilePath),
            InfoBarSeverity.Error));

    private static List<ForwardRule>? ParseImportJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.Deserialize<List<ForwardRule>>(_importJsonOptions);
        }

        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("schemaVersion", out _)
            && root.TryGetProperty("data", out var dataElement)
            && dataElement.ValueKind == JsonValueKind.Array)
        {
            return dataElement.Deserialize<List<ForwardRule>>(_importJsonOptions);
        }

        return null;
    }

    private static ForwardRule NormalizeForPreview(ForwardRule rule) =>
        rule with
        {
            Id = string.IsNullOrWhiteSpace(rule.Id) ? Guid.NewGuid().ToString("N") : rule.Id.Trim(),
            Name = rule.Name?.Trim() ?? string.Empty,
            BindHost = string.IsNullOrWhiteSpace(rule.BindHost)
                ? ForwardingLimits.DefaultBindHost
                : rule.BindHost.Trim(),
            RemoteHost = string.IsNullOrWhiteSpace(rule.RemoteHost) ? null : rule.RemoteHost.Trim(),
        };

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp import slice.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp import slice.
        }
    }
}
