using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sunder.Companions;
using Sunder.Runtime.Contracts;
using Request = Sunder.Runtime.Contracts.RuntimeCompanionManagementRequest;
using Result = Sunder.Runtime.Contracts.RuntimeCompanionManagementResult;

namespace Sunder.App.ViewModels;

internal sealed partial class CompanionMarketViewModel
{
    public bool CanSaveStack => Page is { ManageStacks: true, Request.Operation: "stack" };
    public bool CanExportStack => Page is { ManageStacks: true, Request.Operation: "stack-library" };
    public bool SavedStack => Page is { ManageStacks: true, Request.Operation: "stack-entry" };
    public bool CanInstallRequirements => SavedStack && Page is { ManagePackages: true, Items.Count: > 0 };
    public bool HasForm => Decision?.State == "form";

    public sealed partial class StackField(RuntimeCompanionStackField spec) : ObservableObject
    {
        public string Label { get; } = spec.Label + (spec.Required ? " *" : "");
        public string Description { get; } = spec.Description;
        public bool Option { get; } = spec.Kind == "option";
        public bool Secret { get; } = spec.Kind == "secret";
        public char PasswordCharacter => Secret ? '●' : '\0';
        [ObservableProperty] private bool _selected = spec.Initial == "1";
        [ObservableProperty] private string _value = spec.Initial;
        internal string Answer => Option ? Selected ? "1" : "0" : Value ?? "";
    }

    [ObservableProperty] private IReadOnlyList<StackField> _fields = [];

    partial void OnDecisionChanged(Result? value)
    {
        ClearInputs();
        Fields = value?.Form?.Fields.Select(f => new StackField(f)).ToArray() ?? [];
    }

    internal void ClearInputs()
    {
        foreach (var field in Fields)
            if (field.Secret) field.Value = "";
    }

    [RelayCommand]
    internal Task StackActionAsync(string operation)
    {
        if (Packages || !((operation == "stack-save" && CanSaveStack)
            || (operation == "stack-export" && CanExportStack)
            || (operation is "stack-remove" or "stack-import" && SavedStack)
            || (operation == "stack-packages" && CanInstallRequirements))) return Task.CompletedTask;
        return SendAsync(new(instance, operation, Page!.Request.Id));
    }

    [RelayCommand]
    internal Task ContinueAsync(Result form)
    {
        if (Busy || !HasForm || !ReferenceEquals(Decision, form) || lifetime.IsCancellationRequested)
            return Task.CompletedTask;
        var request = new Request(instance, "stack-step", Ticket: form.Ticket)
        {
            Answers = new(Fields.Select(f => f.Answer).ToArray()),
        };
        if (!CompanionManagementRules.Valid(request) || !CompanionApplicationClient.FitsManagementRequest(request))
        {
            Message = "Use shorter, single-line values. The complete form must fit in 4 KiB.";
            return Task.CompletedTask;
        }
        Decision = null;
        return SendAsync(request);
    }
}
