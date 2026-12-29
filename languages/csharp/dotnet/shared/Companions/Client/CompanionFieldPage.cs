using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.App.Services;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Kind = Sunder.Runtime.Contracts.PackageSettingsFieldKind;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;

namespace Sunder.App.ViewModels;

// The trusted shell owns the form. No input or ticket belongs to a prepared
// package document or a pending package/Stack management review.
internal sealed partial class CompanionFieldPage : ObservableObject, IDisposable
{
    private readonly IRemoteSession _session;
    private readonly CancellationTokenSource _stop;
    private readonly Request _read;
    internal RemoteHostsViewModel.MenuRow Row { get; }
    public string Package => $"{Row.Item.Package.PackageId} · {Row.Item.Package.Version}";
    public IReadOnlyList<Setting> Settings { get; }
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private Edit? _editor;
    internal bool Applying { get; private set; }

    internal CompanionFieldPage(RemoteHostsViewModel.MenuRow row, IRemoteSession session,
        RuntimeCompanionPackagePage catalog, CancellationToken lifetime)
    {
        Row = row;
        Settings = row.Fields.Select(f => new Setting(f)).ToArray();
        _session = session;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session.ConnectionClosed);
        _read = new(catalog.RuntimeInstanceId, "setting") { SessionGeneration = catalog.SessionGeneration };
    }

    public sealed class Setting(RuntimeCompanionSetting item)
    {
        internal RuntimeCompanionSetting Item => item;
        public string Label => item.Label;
        public string Key => item.Kind == Kind.Secret ? $"{item.Key} · Secret" : item.Key;
    }

    public sealed partial class Edit : ObservableObject
    {
        internal Guid Ticket { get; }
        internal RuntimeCompanionSetting Setting { get; }
        public PackageSettingsFieldDescriptor Field { get; }
        public string Label => Field.Label;
        public bool Secret => Field.Kind == Kind.Secret;
        public bool Text => Field.Kind is Kind.Text or Kind.Secret;
        public bool Boolean => Field.Kind == Kind.Boolean;
        public bool Select => Field.Kind == Kind.Select;
        public char PasswordCharacter => Secret ? '●' : '\0';
        public bool CanClear { get; }
        public string Status { get; }
        [ObservableProperty] private string _value = "";
        [ObservableProperty] private bool _enabled;
        [ObservableProperty] private PackageSettingsOptionDescriptor? _option;
        [ObservableProperty] private bool _confirmClear;

        internal Edit(RuntimeCompanionSetting setting, RuntimeCompanionSettingEditor editor, Guid ticket)
        {
            Ticket = ticket;
            Setting = setting;
            Field = editor.Field;
            var current = editor.Value ?? Field.DefaultValue;
            CanClear = editor.Stored && (!Field.IsRequired || !string.IsNullOrWhiteSpace(Field.DefaultValue));
            Status = Secret
                ? editor.Stored ? "Saved on the Host. Enter a new value to replace it." : "No secret saved on the Host."
                : editor.Stored ? "Saved on the Host." : current is null ? "No value set." : "Using the package default.";
            if (Field.Kind == Kind.Text) Value = current ?? "";
            if (Boolean) Enabled = bool.TryParse(current, out var enabled) && enabled;
            if (Select) Option = Field.Options.FirstOrDefault(o => o.Value == current);
        }

        internal string? Answer => Boolean ? Enabled ? "true" : "false" : Select ? Option?.Value : Value ?? "";
    }

    [RelayCommand]
    internal async Task EditFieldAsync(Setting field)
    {
        if (Busy || _stop.IsCancellationRequested || !Settings.Contains(field)) return;
        var request = _read with { Id = field.Item.Identity };
        var token = _stop.Token;
        ClearEdit();
        Busy = true;
        Message = "Checking this setting…";
        try
        {
            var result = await _session.ManageAsync(request, token);
            if (token.IsCancellationRequested) return;
            if (!CompanionManagementRules.Matches(request, result) || result.Editor is not { } editor
                || editor.Field.Key != field.Item.Key || editor.Field.Kind != field.Item.Kind || editor.Field.Label != field.Label
                || CompanionSettingRules.Identity(Row.Item.Package, editor.Field) != field.Item.Identity)
                throw new InvalidDataException();
            Editor = new(field.Item, editor, result.Ticket!.Value);
            Message = "";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            if (!token.IsCancellationRequested) Message = "Couldn’t open this setting. Check access and try again.";
        }
        finally { Busy = false; }
    }

    [RelayCommand]
    internal void CancelEdit()
    {
        if (Busy) return;
        ClearEdit();
        Message = "";
    }

    [RelayCommand]
    private void ReviewClear(Edit edit)
    {
        if (Busy || !edit.CanClear || Editor != edit) return;
        edit.Value = "";
        edit.ConfirmClear = true;
        Message = "";
    }

    [RelayCommand]
    internal async Task ApplyEditAsync(Edit edit)
    {
        if (Busy || _stop.IsCancellationRequested || Editor != edit) return;
        var clear = edit.ConfirmClear;
        if (clear && !edit.CanClear) return;
        var request = _read with
        {
            Operation = clear ? "setting-clear" : "setting-save",
            Id = edit.Setting.Identity, Ticket = edit.Ticket,
        };
        if (!clear)
        {
            if (edit.Answer is not { } answer || (edit.Secret || edit.Field.IsRequired) && string.IsNullOrWhiteSpace(answer))
            {
                Message = "Enter or choose a value before saving.";
                return;
            }
            request = request with { Answers = new([answer]) };
        }
        if (!CompanionManagementRules.Valid(request) || !CompanionApplicationClient.FitsManagementRequest(request))
        {
            Message = "Use a shorter, single-line value.";
            return;
        }
        var token = _stop.Token;
        Busy = Applying = true;
        ClearEdit();
        Message = "Saving on the Host…";
        try
        {
            var result = await _session.ManageAsync(request, token);
            if (token.IsCancellationRequested) return;
            if (!CompanionManagementRules.Matches(request, result)) throw new InvalidDataException();
            Message = clear ? "Cleared on the Host." : "Saved on the Host.";
        }
        catch (Exception error) when (AppPackageUiFaultPolicy.IsRecoverable(error))
        {
            // Never replay a write or echo an exception containing input.
            if (!token.IsCancellationRequested)
                Message = "Couldn’t confirm the change. Open the setting to check it before trying again.";
        }
        finally { Applying = Busy = false; }
    }

    private void ClearEdit()
    {
        if (Editor is { } edit) edit.Value = "";
        Editor = null;
    }

    public void Dispose()
    {
        ClearEdit();
        _stop.Cancel();
        _stop.Dispose();
    }
}
