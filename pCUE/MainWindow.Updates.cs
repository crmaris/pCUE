using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;

namespace pCUE
{
    public partial class MainWindow
    {
        #region Updates
        //The bottom strip sits on the bright green end of the window gradient, where orange and
        //lime wash out. Everything down there is plain white, with yellow reserved for "look at
        //this" (update available, failure, lost signal).
        static readonly System.Windows.Media.Brush UpdateInfoBrush = System.Windows.Media.Brushes.White;
        static readonly System.Windows.Media.Brush UpdateAlertBrush = System.Windows.Media.Brushes.Yellow;

        //Manual and periodic checks use the same unattended installer path.
        private async void Update_Check_Button_Click(object sender, RoutedEventArgs e)
        {
            await RunUpdateCheck(true);
        }

        private void Update_On_Start_Changed(object sender, RoutedEventArgs e)
        {
            Properties.Settings.Default.Update_Check_On_Start = Update_On_Start_CheckBox.IsChecked == true;
            Properties.Settings.Default.Save();
        }

        private async Task RunUpdateCheck(bool interactive)
        {
            if (updateService == null || updateBusy) return;
            updateBusy = true;
            nextUpdateCheckUtc = DateTime.UtcNow.AddMinutes(30);

            if (interactive) Update_Check_Button.IsEnabled = false;
            SetUpdateStatus("Checking for updates...", UpdateInfoBrush);

            try
            {
                AppUpdateInfo info = pendingUpdate ?? await updateService.CheckAsync(Properties.Settings.Default.Update_Manifest_Url);

                switch (info.State)
                {
                    case UpdateCheckState.UpToDate:
                        SetUpdateStatus(info.Message, UpdateInfoBrush);
                        break;

                    case UpdateCheckState.UpdateAvailable:
                        SetUpdateStatus(info.Message, UpdateAlertBrush);
                        pendingUpdate = info;
                        await OfferUpdate(info);
                        break;

                    default:
                        SetUpdateStatus(info.Message, UpdateAlertBrush);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                SetUpdateStatus("Update check cancelled.", UpdateInfoBrush);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: update check failed: " + ex.Message);
                SetUpdateStatus("Update check failed: " + ex.Message, UpdateAlertBrush);
            }
            finally
            {
                updateBusy = false;
                if (interactive) Update_Check_Button.IsEnabled = true;
            }
        }

        //Never replace an application that is actively controlling or recovering cooling hardware.
        private bool CanInstallCoolingUpdate { get { return AppUpdateService.AutomaticUpdateEligible(coolingControllersWindow != null, CoolingControllersWindow.HasSavedRecovery, AcquisitionLeased, rpmHold != null && rpmHold.IsRunning, Corsair_Commander_Connected, IsRemoteMode); } }

        private async Task OfferUpdate(AppUpdateInfo info)
        {
            if (!CanInstallCoolingUpdate) { SetUpdateStatus("Update queued; it will install automatically after controllers are disconnected and saved recovery is restored.", UpdateAlertBrush); return; }
            if (!AppUpdateService.IsInstalledCopy()) { SetUpdateStatus("Automatic updates apply to installed pCUE copies; this development/portable copy will stay open.", UpdateAlertBrush); pendingUpdate = null; return; }

            string installer;
            try
            {
                var progress = new Progress<string>(text => SetUpdateStatus(text, UpdateInfoBrush));
                // Optional signer pin (empty = integrity-only). Set Update_Signer_Thumbprint once a
                // release-signing cert exists; then unsigned/wrong-signer downloads are refused.
                updateService.ExpectedSignerThumbprint = Properties.Settings.Default.Update_Signer_Thumbprint ?? "";
                installer = pendingInstaller ?? await updateService.DownloadVerifiedInstallerAsync(info, progress);
                pendingInstaller = installer;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: update download failed: " + ex.Message);
                SetUpdateStatus("Download failed: " + ex.Message, UpdateAlertBrush);
                pendingUpdate = null;
                pendingInstaller = null;
                return;
            }

            SetUpdateStatus("Downloaded and verified pCUE " + info.AvailableVersion + ".", UpdateInfoBrush);

            try
            {
                // Ownership may change during download. Recheck immediately before launch.
                if (!CanInstallCoolingUpdate) { SetUpdateStatus("Cooling is busy or recovery is pending. Installer was not launched.", UpdateAlertBrush); return; }
                AppUpdateService.VerifyInstallerBeforeLaunch(installer, info.Sha256);
                Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true, Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /PCUEAUTORESTART" });
                suppressCloseConfirm = true;
                Application.Current.Shutdown();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: could not launch installer: " + ex.Message);
                SetUpdateStatus("Could not launch the installer: " + ex.Message, UpdateAlertBrush);
                pendingUpdate = null;
                pendingInstaller = null;
            }
        }

        private void SetUpdateStatus(string text, System.Windows.Media.Brush brush)
        {
            Update_Status_Label.Text = text;
            Update_Status_Label.Foreground = brush;
            Update_Status_Label.ToolTip = text;   //full text on hover; the label trims with ellipsis
        }
        #endregion

        #region Windows Autostart
        private const string AutostartTaskName = "pCUE";

        private bool Startup(bool add)
        {
            // Logon scheduled task (highest privileges), NOT the HKCU Run key: Run + the
            // requireAdministrator manifest means Windows prompts for elevation on EVERY logon
            // ("prompt-start", not silent autostart). A logon task with /rl highest starts
            // elevated without a prompt. The legacy Run value is always removed (migration).
            try
            {
                try
                {
                    using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                               @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (key != null) key.DeleteValue("pCUE", false);
                    }
                }
                catch (Exception ex) { AppLog.Warn("Legacy auto-start cleanup failed: " + ex.Message); }

                if (add)
                {
                    string exe = System.Windows.Forms.Application.ExecutablePath;
                    RunSchtasks("/create /tn \"" + AutostartTaskName + "\" /tr \"\\\"" +
                        exe + "\\\"\" /sc onlogon /rl highest /f");
                    AppLog.Info("Auto-start logon task created.");
                }
                else
                {
                    // Deleting a missing task exits non-zero; that just means "already off".
                    try { RunSchtasks("/delete /tn \"" + AutostartTaskName + "\" /f"); }
                    catch (Exception ex) { Debug.WriteLine("pCUE: auto-start task delete: " + ex.Message); }
                    AppLog.Info("Auto-start logon task removed.");
                }
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("Auto-start task update failed: " + ex.Message);
                return false;
            }
        }

        private static void RunSchtasks(string args)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
            {
                if (p == null) throw new InvalidOperationException("Could not start schtasks.exe.");
                Task<string> stdOut = p.StandardOutput.ReadToEndAsync();
                Task<string> stdErr = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000))
                {
                    try { p.Kill(); } catch { }
                    throw new TimeoutException("schtasks.exe did not finish.");
                }
                if (p.ExitCode != 0)
                {
                    string detail = "";
                    try
                    {
                        Task.WaitAll(new Task[] { stdOut, stdErr }, 2000);
                        detail = ((stdErr.IsCompleted ? stdErr.Result : "") + " " +
                                  (stdOut.IsCompleted ? stdOut.Result : "")).Trim();
                    }
                    catch { }
                    throw new InvalidOperationException("schtasks.exe failed: " + detail);
                }
            }
        }

        private async void Autostart(object sender, RoutedEventArgs e)
        {
            if (remoteSnapshotApplying) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.SetAutoStartAsync(autostartCheckBox.IsChecked == true));
                return;
            }

            try
            {
                bool want = autostartCheckBox.IsChecked == true;
                if (!this.Startup(want))
                {
                    remoteSnapshotApplying = true;
                    try { autostartCheckBox.IsChecked = !want; }
                    finally { remoteSnapshotApplying = false; }
                    return;
                }
                Properties.Settings.Default.AutoStart1 = want;
                Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                AppLog.Warn("Auto-start setting failed: " + ex.Message);
            }
        }
        #endregion
    }
}
