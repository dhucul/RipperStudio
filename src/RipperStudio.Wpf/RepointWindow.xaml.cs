using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using RipperStudio.Core.Ripping;

namespace RipperStudio.Wpf;

/// <summary>One external stub the user can repoint to an import or custom name.</summary>
public sealed class RepointEntry
{
    public ulong Va { get; init; }
    public string Stub { get; init; } = "";
    public string Kind { get; init; } = "";
    public string RepointTo { get; set; } = "";
}

/// <summary>
/// Dialog for the original tutorial's step 7: assign each external stub (endpoint,
/// unfollowed call, out-of-rip branch) a real name — an import or a custom label.
/// </summary>
public partial class RepointWindow : Window
{
    private readonly List<RepointEntry> _entries;

    /// <summary>The edited entries (read after the dialog returns true).</summary>
    public IReadOnlyList<RepointEntry> Entries => _entries;

    public RepointWindow(
        IEnumerable<(ulong Va, string Stub, string Kind)> externals,
        IEnumerable<string> importNames,
        IReadOnlyDictionary<ulong, string> currentRenames)
    {
        InitializeComponent();
        _entries = externals.Select(x => new RepointEntry
        {
            Va = x.Va,
            Stub = x.Stub,
            Kind = x.Kind,
            RepointTo = currentRenames.TryGetValue(x.Va, out var n) ? n : "",
        }).ToList();
        ExternalsList.ItemsSource = _entries;
        ImportsList.ItemsSource = importNames.ToList();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        RepointEntry? invalid = _entries.FirstOrDefault(entry =>
        {
            string name = (entry.RepointTo ?? "").Trim();
            return name.Length > 0 && !RipEngine.IsValidMasmIdentifier(name);
        });
        if (invalid is not null)
        {
            MessageBox.Show(this,
                $"'{invalid.RepointTo}' is not a valid MASM symbol name.",
                "Invalid symbol", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }

    private void OnImportDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ImportsList.SelectedItem is string name)
            try { Clipboard.SetText(name); } catch { /* clipboard busy */ }
    }
}
