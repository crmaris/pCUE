using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace pCUE
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        // Single instance: two pCUEs fight over the same Commander HID device (the second gets
        // "Cannot open Commander Pro!"). The first instance wins; later ones exit silently.
        private static System.Threading.Mutex _singleInstance;

        protected override void OnStartup(StartupEventArgs e)
        {
            bool created;
            try
            {
                _singleInstance = new System.Threading.Mutex(true,
                    @"Global\pCUE_Cybenetics_SingleInstance", out created);
            }
            catch
            {
                created = true;
            }
            if (!created)
            {
                Shutdown();
                return;
            }

            DispatcherUnhandledException += (s, args) =>
            {
                try
                {
                    AppLog.Error("Unhandled UI exception: " + args.Exception);
                    args.Handled = true;
                    MessageBox.Show("pCUE hit an unexpected error and logged it. Fans keep their current setting.",
                        "pCUE", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                catch { args.Handled = false; }
            };

            // One-time settings migration guard. AssemblyVersion is pinned at 1.1.0.0 precisely so
            // the settings store never versions out from under the user, but if an older version's
            // user.config exists (or the pin is ever lifted), running Upgrade() unconditionally on
            // every launch would overwrite current settings with the old copy. Guard with a flag.
            try
            {
                if (!pCUE.Properties.Settings.Default.SettingsUpgraded)
                {
                    pCUE.Properties.Settings.Default.Upgrade();
                    pCUE.Properties.Settings.Default.SettingsUpgraded = true;
                    pCUE.Properties.Settings.Default.Save();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("pCUE: settings upgrade failed: " + ex.Message);
            }

            base.OnStartup(e);
        }
    }
}
