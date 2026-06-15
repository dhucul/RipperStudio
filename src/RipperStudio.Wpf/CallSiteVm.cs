using System.ComponentModel;

namespace RipperStudio.Wpf;

/// <summary>
/// Bindable row for the per-call follow picker. <see cref="Followed"/> drives the
/// checkbox; <see cref="Editable"/> enables it only in Selected mode for internal
/// calls (you can't recurse into an import/endpoint/external target).
/// </summary>
public sealed class CallSiteVm : INotifyPropertyChanged
{
    public ulong SiteVa { get; init; }
    public ulong TargetVa { get; init; }
    public bool IsInternal { get; init; }
    public bool IsEndpoint { get; init; }

    private bool _followed;
    public bool Followed
    {
        get => _followed;
        set { if (_followed != value) { _followed = value; OnChanged(nameof(Followed)); } }
    }

    private bool _editable;
    public bool Editable
    {
        get => _editable;
        set { if (_editable != value) { _editable = value; OnChanged(nameof(Editable)); } }
    }

    public string Site => $"0x{SiteVa:X}";
    public string Target => $"0x{TargetVa:X}";
    public string Kind => IsEndpoint ? "endpoint" : IsInternal ? "internal" : "external";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
