using System.Windows;
using OpenNetLimit.UI.Services;

namespace OpenNetLimit.UI;

/// <summary>
/// Asks before closing with Ask mode on or changing the Windows service.
/// Its buttons say what they do, and Enter goes to the one that loses nothing.
/// </summary>
public partial class ChoiceDialog : Window
{
    private ChoiceDialog(string question, string message, string action, bool canHide = false)
    {
        LocalizationManager.ApplyFlowDirection(this);
        InitializeComponent();
        QuestionText.Text = LocalizationManager.Text(question);
        MessageText.Text = LocalizationManager.Text(message);
        ConfirmButton.Content = LocalizationManager.Text(action);
        TrayButton.Visibility = canHide ? Visibility.Visible : Visibility.Collapsed;
        var safest = canHide ? TrayButton : CancelButton;
        safest.IsDefault = true;
        Loaded += (_, _) => safest.Focus();
    }

    public WindowCloseAction Choice { get; private set; } = WindowCloseAction.Cancel;

    /// <summary>The window is closing while Ask mode is on.</summary>
    public static ChoiceDialog ForAskMode() =>
        new("Ask_CloseWarningTitle", "Ask_CloseWarningMessage", "Choice_ExitAnyway", canHide: true);

    /// <summary>Exit was picked in the tray menu, where hiding to the tray is no answer.</summary>
    public static ChoiceDialog ForAskModeFromTray() =>
        new("Ask_CloseWarningTitle", "Ask_CloseWarningMessage", "Choice_ExitAnyway");

    internal static ChoiceDialog ForInstallService(bool monitorOnly)
    {
        var dialog = new ChoiceDialog("Monitoring_InstallTitle", "Monitoring_InstallBody", "Setup_InstallService");
        dialog.MonitorOnlyOption.Visibility = Visibility.Visible;
        dialog.MonitorOnlyOption.IsChecked = monitorOnly;
        return dialog;
    }

    internal static ChoiceDialog ForHistoryReset()
    {
        var dialog = new ChoiceDialog("History_ResetTitle", "History_ResetBody", "History_ResetConfirm");
        dialog.ConfirmButton.SetResourceReference(StyleProperty, "DangerButton");
        return dialog;
    }

    internal static ChoiceDialog ForStorageChange() =>
        new("Storage_Title", "Storage_Confirm", "Storage_Apply");

    internal static ChoiceDialog ForUninstallService() =>
        new("Monitoring_UninstallTitle", "Monitoring_UninstallBody", "Monitoring_Uninstall");

    internal static ChoiceDialog ForEnableService() =>
        new("Monitoring_EnableTitle", "Monitoring_EnableBody", "Monitoring_Start");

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

    private void OnConfirm(object sender, RoutedEventArgs e) => Close(WindowCloseAction.Close);

    private void OnHideToTray(object sender, RoutedEventArgs e) => Close(WindowCloseAction.HideToTray);

    private void Close(WindowCloseAction choice)
    {
        Choice = choice;
        DialogResult = true;
    }
}
