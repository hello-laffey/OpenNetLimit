using System.Windows;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

/// <summary>
/// Asks before the app closes while it's in the middle of something. Its buttons say what they do,
/// and Enter goes to the one that loses nothing.
/// </summary>
public partial class ChoiceDialog : Window
{
    private ChoiceDialog(bool canHide)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        QuestionText.Text = LocalizationManager.Text("Ask_CloseWarningTitle");
        MessageText.Text = LocalizationManager.Text("Ask_CloseWarningMessage");
        TrayButton.Visibility = canHide ? Visibility.Visible : Visibility.Collapsed;
        var safest = canHide ? TrayButton : CancelButton;
        safest.IsDefault = true;
        Loaded += (_, _) => safest.Focus();
    }

    public WindowCloseAction Choice { get; private set; } = WindowCloseAction.Cancel;

    /// <summary>The window is closing while Ask mode is on.</summary>
    public static ChoiceDialog ForAskMode() => new(canHide: true);

    /// <summary>Exit was picked in the tray menu, where hiding to the tray is no answer.</summary>
    public static ChoiceDialog ForAskModeFromTray() => new(canHide: false);

    /// <summary>Shows it over the owner, or in the middle of the screen while the owner is in the tray.</summary>
    public WindowCloseAction Ask(Window owner)
    {
        if (owner.IsVisible)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = true;
        }
        ShowDialog();
        return Choice;
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close(WindowCloseAction.Close);

    private void OnHideToTray(object sender, RoutedEventArgs e) => Close(WindowCloseAction.HideToTray);

    private void Close(WindowCloseAction choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
