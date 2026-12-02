using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using LocalPilot.Acp.Management;
using LocalPilot.Ssms.Chat;
using LocalPilot.Ssms.Ui;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;

namespace LocalPilot.Ssms.Settings;

/// <summary>A section in the Settings page's list.</summary>
public sealed class SectionViewModel : Observable
{
    private bool isSelected;

    public SectionViewModel(SettingsSection section)
    {
        this.Id = section.Id;
        this.Title = section.Title;
        this.Icon = Monikers.Get(section.Icon);
    }

    public string Id { get; }

    public string Title { get; }

    public ImageMoniker Icon { get; }

    public bool IsSelected { get => this.isSelected; set => this.Set(ref this.isSelected, value); }
}

/// <summary>A label and value, optionally with Open.</summary>
public sealed class InfoRowViewModel
{
    public InfoRowViewModel(string label, string value, ICommand? open)
    {
        this.Label = label;
        this.Value = value;
        this.OpenCommand = open;
    }

    public string Label { get; }

    public string Value { get; }

    public ICommand? OpenCommand { get; }

    public bool CanOpen => this.OpenCommand is not null;
}

/// <summary>A key and a label (presets, levels, gallery sources).</summary>
public sealed record ChoiceItem(string Key, string Label);

public sealed class ProviderRowViewModel
{
    public ProviderRowViewModel(ProviderInfo p, ICommand test, ICommand toggle, ICommand setKey, ICommand removeKey, ICommand remove)
    {
        this.Name = p.Name;
        this.Detail = SettingsText.ProviderDetail(p);
        this.Status = p.StatusText;
        this.KeyText = p.KeyText;
        this.Icon = !p.Enabled ? KnownMonikers.StatusNotStarted : SettingsText.ProviderOk(p) ? KnownMonikers.StatusOK : KnownMonikers.StatusError;
        this.ToggleLabel = p.Enabled ? "_Disable" : "_Enable";
        this.CanChange = !p.Managed;
        this.HasKey = p.KeySource == "keychain";
        this.TestCommand = test;
        this.ToggleCommand = toggle;
        this.SetKeyCommand = setKey;
        this.RemoveKeyCommand = removeKey;
        this.RemoveCommand = remove;
    }

    public string Name { get; }

    public string Detail { get; }

    public string Status { get; }

    public string KeyText { get; }

    public ImageMoniker Icon { get; }

    public string ToggleLabel { get; }

    /// <summary>Not an organization provider (those cannot be disabled or removed).</summary>
    public bool CanChange { get; }

    public bool HasKey { get; }

    public string AutomationName => $"{this.Name}: {this.Status}";

    public ICommand TestCommand { get; }

    public ICommand ToggleCommand { get; }

    /// <summary>The parameter is the row's PasswordBox (its value goes to the agent's secret store, then is cleared).</summary>
    public ICommand SetKeyCommand { get; }

    public ICommand RemoveKeyCommand { get; }

    public ICommand RemoveCommand { get; }
}

public sealed class ModelRowViewModel
{
    public ModelRowViewModel(ModelEntry m, ICommand setDefault)
    {
        this.Name = m.Name;
        this.Id = m.Id;
        this.Detail = SettingsText.ModelDetail(m);
        this.IsDefault = m.IsDefault;
        this.SetDefaultCommand = setDefault;
    }

    public string Name { get; }

    public string Id { get; }

    public string Detail { get; }

    public bool IsDefault { get; }

    public bool CanSetDefault => !this.IsDefault;

    public ICommand SetDefaultCommand { get; }
}

public sealed class JobRowViewModel
{
    public JobRowViewModel(ModelJobInfo j, ICommand cancel)
    {
        this.Model = j.Model;
        this.Detail = j.Error ?? j.Detail;
        this.Percent = Math.Max(0, j.Percent);
        this.IsIndeterminate = j.Percent < 0 && j.IsRunning;
        this.IsRunning = j.IsRunning;
        this.Failed = j.Status == "error";
        this.CancelCommand = cancel;
    }

    public string Model { get; }

    public string Detail { get; }

    public int Percent { get; }

    public bool IsIndeterminate { get; }

    public bool IsRunning { get; }

    public bool Failed { get; }

    public string AutomationName => this.IsRunning ? $"Downloading {this.Model}, {this.Percent} percent" : $"{this.Model}: {this.Detail}";

    public ICommand CancelCommand { get; }
}

public sealed class ApprovalPresetViewModel
{
    public ApprovalPresetViewModel(string title, string description, bool isCurrent, ICommand apply)
    {
        this.Title = title;
        this.Description = description;
        this.IsCurrent = isCurrent;
        this.ApplyCommand = apply;
    }

    public string Title { get; }

    public string Description { get; }

    public bool IsCurrent { get; }

    public string AutomationName => this.IsCurrent ? $"{this.Title} (current)" : this.Title;

    public ICommand ApplyCommand { get; }
}

/// <summary>One approval kind with its level picker (Ask / Allow / Block, plus Allow safe commands for terminal commands).</summary>
public sealed class ApprovalKindViewModel : Observable
{
    private readonly Func<string, Task> save;
    private string level;

    public ApprovalKindViewModel(ApprovalKind kind, string level, string? lockReason, Func<string, bool> refused, Func<string, Task> save)
    {
        this.Label = kind.Label;
        this.Detail = kind.Detail;
        this.level = level;
        this.save = save;
        this.LockReason = lockReason;
        foreach (var (key, text) in SettingsText.Levels(kind.Kind == "terminal"))
        {
            // A level the organization refuses is not offered (the current value stays listed, so it shows).
            if (!refused(key) || key == level)
            {
                this.Levels.Add(new ChoiceItem(key, text));
            }
        }
    }

    public string Label { get; }

    public string Detail { get; }

    /// <summary>Not locked by the organization's policy.</summary>
    public bool CanChange => this.LockReason is null;

    public string? LockReason { get; }

    public ObservableCollection<ChoiceItem> Levels { get; } = new();

    public string Level
    {
        get => this.level;
        set
        {
            if (this.CanChange && !string.IsNullOrEmpty(value) && this.Set(ref this.level, value))
            {
                _ = this.save(value);
            }
        }
    }
}

public sealed class McpRowViewModel
{
    public McpRowViewModel(McpServerInfo s, ICommand? signIn, ICommand toggle, ICommand remove)
    {
        this.Name = s.Name;
        this.Detail = $"{s.Transport} · {s.Target}";
        this.Source = SettingsText.McpSource(s.Source);
        this.ToggleLabel = s.Enabled ? "_Disable" : "_Enable";
        this.Editable = s.Editable;
        this.Icon = s.Enabled ? KnownMonikers.StatusOK : KnownMonikers.StatusNotStarted;
        this.SignInCommand = signIn;
        this.ToggleCommand = toggle;
        this.RemoveCommand = remove;
    }

    public string Name { get; }

    public string Detail { get; }

    public string Source { get; }

    public string ToggleLabel { get; }

    /// <summary>A user or project server (policy, setting and plugin servers cannot be changed here).</summary>
    public bool Editable { get; }

    public ImageMoniker Icon { get; }

    public bool CanSignIn => this.SignInCommand is not null;

    public ICommand? SignInCommand { get; }

    public ICommand ToggleCommand { get; }

    public ICommand RemoveCommand { get; }
}

public sealed class SecretRowViewModel
{
    public SecretRowViewModel(SecretInfo s, ICommand replace, ICommand delete)
    {
        this.Name = s.Name;
        this.UsedBy = SettingsText.SecretUsedBy(s);
        this.Changed = SettingsText.SecretChanged(s, CultureInfo.CurrentCulture);
        this.ReplaceCommand = replace;
        this.DeleteCommand = delete;
    }

    public string Name { get; }

    public string UsedBy { get; }

    public string Changed { get; }

    /// <summary>The parameter is the row's PasswordBox.</summary>
    public ICommand ReplaceCommand { get; }

    public ICommand DeleteCommand { get; }
}

public sealed class MemoryRowViewModel
{
    public MemoryRowViewModel(MemoryNoteInfo n, ICommand? open, ICommand delete)
    {
        this.Name = n.Name;
        this.Detail = SettingsText.MemoryDetail(n);
        this.OpenCommand = open;
        this.DeleteCommand = delete;
    }

    public string Name { get; }

    public string Detail { get; }

    public bool CanOpen => this.OpenCommand is not null;

    public ICommand? OpenCommand { get; }

    public ICommand DeleteCommand { get; }
}

public sealed class SkillRowViewModel
{
    public SkillRowViewModel(SkillInfo s, ICommand toggle, ICommand? open, ICommand? remove)
    {
        this.Name = s.Name;
        this.Description = s.Description;
        this.Detail = SettingsText.SkillDetail(s);
        this.Icon = s.Disabled ? KnownMonikers.StatusNotStarted : KnownMonikers.StatusOK;
        this.ToggleLabel = s.Disabled ? "_Enable" : "_Disable";
        this.CanToggle = s.Disabled || !s.AlwaysEnabled;
        this.ToggleCommand = toggle;
        this.OpenCommand = open;
        this.RemoveCommand = remove;
    }

    public string Name { get; }

    public string Description { get; }

    public string Detail { get; }

    public ImageMoniker Icon { get; }

    public string ToggleLabel { get; }

    public bool CanToggle { get; }

    public ICommand ToggleCommand { get; }

    public bool CanOpen => this.OpenCommand is not null;

    public ICommand? OpenCommand { get; }

    public bool CanRemove => this.RemoveCommand is not null;

    public ICommand? RemoveCommand { get; }
}

/// <summary>A gallery model; its versions load when the row is expanded.</summary>
public sealed class GalleryRowViewModel : Observable
{
    private bool tagsShown;
    private string tagsText = string.Empty;

    public GalleryRowViewModel(GalleryModel m)
    {
        this.Name = m.Name;
        this.Description = m.Description;
        this.Facts = m.Facts;
    }

    public string Name { get; }

    public string Description { get; }

    public string Facts { get; }

    public bool TagsShown
    {
        get => this.tagsShown;
        set
        {
            if (this.Set(ref this.tagsShown, value))
            {
                this.Raise(nameof(this.ToggleLabel));
            }
        }
    }

    public string ToggleLabel => this.tagsShown ? "Hide _versions" : "_Versions";

    /// <summary>"Loading versions…", an error, or empty when the versions are listed.</summary>
    public string TagsText
    {
        get => this.tagsText;
        set
        {
            if (this.Set(ref this.tagsText, value))
            {
                this.Raise(nameof(this.HasTagsText));
            }
        }
    }

    public bool HasTagsText => this.tagsText.Length > 0;

    public ObservableCollection<GalleryTagRowViewModel> Tags { get; } = new();

    public ICommand? ShowTagsCommand { get; set; }
}

public sealed class GalleryTagRowViewModel
{
    public GalleryTagRowViewModel(GalleryTag t, IEnumerable<GalleryInstallViewModel> installs)
    {
        this.Tag = t.Tag;
        this.Facts = t.Facts;
        this.Installs = installs.ToList();
    }

    public string Tag { get; }

    public string Facts { get; }

    public IReadOnlyList<GalleryInstallViewModel> Installs { get; }
}

public sealed record GalleryInstallViewModel(string Label, string AutomationName, ICommand DownloadCommand);
