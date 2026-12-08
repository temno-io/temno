using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Temno.App.Theme;
using Temno.Core.Models;
using Temno.Core.Ui;

namespace Temno.App.Controls.Shared;

/// <summary>
/// Style, Roundness and Padding rows for one text box (the caption background or the Highlight
/// Block). Reads and writes a <see cref="BoxLook"/>; fields left at their defaults stay unset so
/// the box renders exactly as it does without a look.
/// </summary>
public sealed partial class BoxLookRows : UserControl
{
    private readonly string _purpose;
    private readonly ComboBox _materialBox = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly EditorRow _materialRow;
    private readonly UnitNumberField _roundnessField = new();
    private readonly EditorRow _roundnessRow;
    private readonly UnitNumberField _paddingField = new();
    private readonly EditorRow _paddingRow;
    private bool _syncing;

    /// <param name="purpose">Used in accessible names, e.g. "Background" or "Highlight".</param>
    /// <param name="defaultRoundnessPercent">Roundness the renderer's default box reads as.</param>
    /// <param name="defaultPaddingPercent">Padding the renderer's default box uses, % of font size.</param>
    /// <param name="roundnessHelp">Roundness tooltip, when this box has its own rule to explain.</param>
    /// <param name="paddingHelp">Padding tooltip, when this box has its own rule to explain.</param>
    public BoxLookRows(
        string purpose,
        double defaultRoundnessPercent,
        double defaultPaddingPercent,
        string? roundnessHelp = null,
        string? paddingHelp = null)
    {
        _purpose = purpose;
        IsTabStop = false;

        foreach (var material in BoxLook.Materials)
            _materialBox.Items.Add(new ComboBoxItem { Content = MaterialName(material), Tag = material });
        _materialBox.SelectedIndex = 0;
        AutomationProperties.SetName(_materialBox, $"{purpose} style");
        _materialRow = new EditorRow
        {
            Label = "Style",
            LabelHelp = "Solid, Gradient (soft vertical sheen), Glass (translucent with a light edge), Glow (soft halo), or Underline (bar under the text).",
            RowContent = _materialBox,
        };

        _roundnessField.Spec = new UnitFieldSpec
        {
            Unit = "%", Minimum = 0, Maximum = 100, Step = 1, UnitsPerPixel = 0.5, Default = defaultRoundnessPercent,
        };
        _roundnessField.Value = defaultRoundnessPercent;
        AutomationProperties.SetName(_roundnessField, $"{purpose} roundness");
        _roundnessRow = new EditorRow
        {
            Label = "Roundness",
            LabelHelp = roundnessHelp ?? "Corner rounding: 0% is square, 100% is a full pill.",
            RowContent = _roundnessField,
        };

        _paddingField.Spec = new UnitFieldSpec
        {
            Unit = "%", Minimum = 0, Maximum = 80, Step = 1, UnitsPerPixel = 0.5, Default = defaultPaddingPercent,
        };
        _paddingField.Value = defaultPaddingPercent;
        AutomationProperties.SetName(_paddingField, $"{purpose} padding");
        _paddingRow = new EditorRow
        {
            Label = "Padding",
            LabelHelp = paddingHelp ?? "Space between the text and the box edge, as a percentage of the font size.",
            RowContent = _paddingField,
        };

        Content = new StackPanel
        {
            Spacing = AppTheme.Spacing.Xxs,
            Children = { _materialRow, _roundnessRow, _paddingRow },
        };

        _materialBox.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            SyncResets();
            Changed?.Invoke(this, false);
        };
        _materialRow.ResetRequested += (_, _) =>
        {
            _materialBox.SelectedIndex = 0;
        };
        WireNumeric(_roundnessField, _roundnessRow);
        WireNumeric(_paddingField, _paddingRow);
        SyncResets();
    }

    /// <summary>Raised on every edit; the flag is true for live numeric edits (typing, scrub).</summary>
    public event EventHandler<bool>? Changed;

    /// <summary>Raised when a numeric field commits (focus loss, Enter, or scrub end).</summary>
    public event EventHandler? CommitRequested;

    /// <summary>Raised when Escape cancels a live typed edit in a numeric field.</summary>
    public event EventHandler? CancelRequested;

    /// <summary>Flushes any pending typed text in Roundness or Padding.</summary>
    public void CommitPendingEdits()
    {
        _roundnessField.CommitPendingEdit();
        _paddingField.CommitPendingEdit();
    }

    /// <summary>The look the rows show, or null when every row is at its default.</summary>
    public BoxLook? Look
    {
        get
        {
            var look = new BoxLook
            {
                Material = SelectedMaterial == BoxLook.Solid ? null : SelectedMaterial,
                Roundness = _roundnessField.DiffersFromDefault ? Math.Round(_roundnessField.Value, 2) / 100.0 : null,
                Padding = _paddingField.DiffersFromDefault ? Math.Round(_paddingField.Value, 2) / 100.0 : null,
            };
            return look.IsDefault ? null : look;
        }
        set
        {
            _syncing = true;
            try
            {
                var material = BoxLook.NormalizeMaterial(value?.Material);
                _materialBox.SelectedIndex = Math.Max(0, Array.IndexOf(BoxLook.Materials, material));
                _roundnessField.Value = value?.Roundness is { } r ? r * 100.0 : _roundnessField.Spec.Default;
                _paddingField.Value = value?.Padding is { } p ? p * 100.0 : _paddingField.Spec.Default;
                SyncResets();
            }
            finally
            {
                _syncing = false;
            }
        }
    }

    private string SelectedMaterial
        => _materialBox.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : BoxLook.Solid;

    private void WireNumeric(UnitNumberField field, EditorRow row)
    {
        field.ValueChanged += (_, _) =>
        {
            if (_syncing) return;
            SyncResets();
            Changed?.Invoke(this, true);
        };
        field.LostFocus += (_, _) => { if (!_syncing) CommitRequested?.Invoke(this, EventArgs.Empty); };
        field.CommitRequested += (_, _) => { if (!_syncing) CommitRequested?.Invoke(this, EventArgs.Empty); };
        field.ScrubCompleted += (_, _) => { if (!_syncing) CommitRequested?.Invoke(this, EventArgs.Empty); };
        field.EditCanceled += (_, _) => { if (!_syncing) { SyncResets(); CancelRequested?.Invoke(this, EventArgs.Empty); } };
        field.RegisterPropertyChangedCallback(UnitNumberField.ValueProperty, (_, _) => SyncResets());
        row.ResetRequested += (_, _) =>
        {
            _syncing = true;
            try { field.ResetToDefault(); }
            finally { _syncing = false; }
            SyncResets();
            Changed?.Invoke(this, false);
        };
    }

    private void SyncResets()
    {
        _materialRow.CanReset = SelectedMaterial != BoxLook.Solid;
        _roundnessRow.CanReset = _roundnessField.DiffersFromDefault;
        _paddingRow.CanReset = _paddingField.DiffersFromDefault;
    }

    public static string MaterialName(string material) => material switch
    {
        BoxLook.Gradient => "Gradient",
        BoxLook.Glass => "Glass",
        BoxLook.Glow => "Glow",
        BoxLook.Underline => "Underline",
        _ => "Solid",
    };
}
