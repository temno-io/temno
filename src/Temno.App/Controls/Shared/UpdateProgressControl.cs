using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Temno.App.Theme;
using Temno.Core.Updates;

namespace Temno.App.Controls.Shared;

/// <summary>
/// Shared loading bar for in-app Temno update installation, used in both the install progress dialog
/// (<see cref="Services.AppUpdateService"/>) and Settings → Updates (<see cref="SettingsControl"/>).
/// Shows the active stage, percentage when determinate, a full-width WinUI <see cref="ProgressBar"/>,
/// and step/byte-count detail.
/// </summary>
public sealed class UpdateProgressControl : UserControl
{
    private readonly TextBlock _statusText;
    private readonly TextBlock _percentText;
    private readonly ProgressBar _progressBar;
    private readonly TextBlock _detailText;

    public UpdateProgressControl()
    {
        _statusText = new TextBlock
        {
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.PrimaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_statusText, "UpdateInstallStatusLabel");
        AutomationProperties.SetLiveSetting(_statusText, AutomationLiveSetting.Polite);

        _percentText = new TextBlock
        {
            FontSize = AppTheme.FontSize.SmMd,
            Foreground = AppTheme.Text.SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(_percentText, "UpdateInstallPercentLabel");

        var header = new Grid { ColumnSpacing = AppTheme.Spacing.SmMd };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_statusText, 0);
        Grid.SetColumn(_percentText, 1);
        header.Children.Add(_statusText);
        header.Children.Add(_percentText);

        _progressBar = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            IsIndeterminate = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = AppTheme.Spacing.Sm,
            MinHeight = AppTheme.Spacing.Sm,
            CornerRadius = AppTheme.CornerRadius.Xs,
            BorderThickness = new Thickness(0),
            Foreground = AppTheme.Accent.BrandBrush,
            Background = new SolidColorBrush(Colors.Transparent),
        };
        _progressBar.Resources["ProgressBarTrackHeight"] = AppTheme.Spacing.Sm;
        _progressBar.Resources["ProgressBarForeground"] = AppTheme.Accent.BrandBrush;
        AutomationProperties.SetAutomationId(_progressBar, "UpdateInstallProgressBar");
        AutomationProperties.SetName(_progressBar, "Update installation progress");

        // WinUI's default ProgressBar template hides its internal track in the Indeterminate state and uses a
        // near-square track corner radius; host the bar inside a tokenized rounded track so both states match.
        var barTrack = new Border
        {
            Background = AppTheme.Background.ProminentBrush,
            CornerRadius = AppTheme.CornerRadius.Xs,
            Height = AppTheme.Spacing.Sm,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = _progressBar,
        };

        _detailText = new TextBlock
        {
            FontSize = AppTheme.FontSize.Sm,
            Foreground = AppTheme.Text.TertiaryBrush,
            TextWrapping = TextWrapping.WrapWholeWords,
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetAutomationId(_detailText, "UpdateInstallDetailLabel");

        var root = new StackPanel
        {
            Spacing = AppTheme.Spacing.Sm,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        root.Children.Add(header);
        root.Children.Add(barTrack);
        root.Children.Add(_detailText);

        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        Content = root;
    }

    public void Apply(UpdateInstallProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);

        _statusText.Text = progress.Label;
        AutomationProperties.SetName(_statusText, progress.Label);

        if (progress.Percent is int percent)
        {
            _progressBar.IsIndeterminate = false;
            _progressBar.Value = Math.Clamp(progress.Fraction!.Value * 100.0, 0.0, 100.0);
            var percentText = string.Create(CultureInfo.InvariantCulture, $"{percent}%");
            _percentText.Text = percentText;
            _percentText.Visibility = Visibility.Visible;
            AutomationProperties.SetName(_progressBar, $"{progress.Label} {percentText}");
        }
        else
        {
            _progressBar.IsIndeterminate = true;
            _progressBar.Value = 0;
            _percentText.Text = "";
            _percentText.Visibility = Visibility.Collapsed;
            AutomationProperties.SetName(_progressBar, progress.Label);
        }

        if (string.IsNullOrWhiteSpace(progress.Detail))
        {
            _detailText.Text = "";
            _detailText.Visibility = Visibility.Collapsed;
        }
        else
        {
            _detailText.Text = progress.Detail;
            _detailText.Visibility = Visibility.Visible;
            AutomationProperties.SetName(_detailText, progress.Detail);
        }
    }
}
