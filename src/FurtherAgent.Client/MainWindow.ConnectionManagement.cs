using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FurtherAgent.Core;

namespace FurtherAgent.Client;

public partial class MainWindow
{
    private (Button Sender, Func<Task> Apply)? pendingConnectionChange;

    private void AskConnectionChange(Button sender, string title, string device, string description,
        string action, Func<Task> apply)
    {
        if (pendingConnectionChange is not null) return;
        pendingConnectionChange = (sender, apply);
        ConfirmationTitle.Text = title;
        ConfirmationDevice.Text = device;
        ConfirmationDevice.ToolTip = device;
        ConfirmationHint.Text = description;
        ConfirmConnectionChange.Content = action;
        if (sender == DeleteConnectionButton) ConnectOverlay.Visibility = Visibility.Collapsed;
        MainSurface.IsEnabled = false;
        ConnectionConfirmation.Visibility = Visibility.Visible;
        CancelConnectionChange.Focus();
    }

    private void DismissConnectionChange()
    {
        if (pendingConnectionChange is not { } change) return;
        pendingConnectionChange = null;
        ConnectionConfirmation.Visibility = Visibility.Collapsed;
        MainSurface.IsEnabled = true;
        if (change.Sender == DeleteConnectionButton) ConnectOverlay.Visibility = Visibility.Visible;
        change.Sender.Focus();
    }

    private void Confirmation_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DismissConnectionChange();
    }

    private void CancelConnectionChange_Click(object sender, RoutedEventArgs e) => DismissConnectionChange();

    private async void ConfirmConnectionChange_Click(object sender, RoutedEventArgs e)
    {
        if (pendingConnectionChange is not { } change) return;
        DismissConnectionChange();
        try { await change.Apply(); }
        catch (Exception ex) { Error(ex); }
    }

    private void DeleteConnection_Click(object sender, RoutedEventArgs e)
    {
        if (SavedConnectionsList.SelectedItem is not SavedConnection selected) return;
        if (connectionAttempt is not null) { ConnectError.Text = "正在连接，请稍后再删除。"; return; }
        AskConnectionChange(DeleteConnectionButton, "删除这条连接？", selected.Name,
            "只删除这台电脑上保存的连接，当前会话仍会保持在线。下次连接需要重新输入授权码。",
            "删除连接", () =>
            {
                if (connectionAttempt is not null || !ReferenceEquals(SavedConnectionsList.SelectedItem, selected)) return Task.CompletedTask;
                connectionStore.Forget(selected);
                if (failedSavedConnection is { } failed &&
                    DeviceConnectionPool<DeviceContext>.Identity(failed.Server, failed.Code) ==
                    DeviceConnectionPool<DeviceContext>.Identity(selected.Server, selected.Code))
                    failedSavedConnection = null;
                SavedConnectionsList.ItemsSource = connectionStore.List(relayAddress);
                RemoteCode.Clear(); ConnectionName.Clear();
                ConnectError.Text = "已删除所选连接。";
                return Task.CompletedTask;
            });
    }

    private void ResetPairing_Click(object sender, RoutedEventArgs e)
    {
        if (!ResetPairingButton.IsEnabled) return;
        string name = LocalHostName;
        string label = LocalBackend.SelectedIndex == 0 ? name + " · Codex 桌面" : name;
        AskConnectionChange(ResetPairingButton, "重置本机配对码？", label,
            "将停止此接入端的共享，已连接的设备会断开。原配对码将失效，重新开启共享后需要用新码配对。日常重启或更新无需重置。",
            "重置配对码", async () =>
            {
                if (!ShareButton.IsEnabled || name != LocalHostName) return;
                ShareButton.IsEnabled = ResetPairingButton.IsEnabled = LocalBackend.IsEnabled = false;
                try
                {
                    // Use the host's identity scope even before sharing starts. The
                    // built-in HTTPS address can refer to an older fixed-IP key.
                    using var registry = new RegistryClient(relayAddress);
                    string path = DeviceIdentity.DefaultPath(registry.ServerIdentity, name);
                    await StopSharingAsync();
                    DeviceIdentity.Reset(path);
                    LocalCode.Text = "身份已重置，下次开启共享后显示新码";
                    HostStatus.Text = "共享已停止，旧配对码已失效。";
                }
                finally
                {
                    ShareButton.IsEnabled = ResetPairingButton.IsEnabled = true;
                    LocalBackend.IsEnabled = host is null;
                }
            });
    }
}
