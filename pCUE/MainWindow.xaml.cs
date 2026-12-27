using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

public enum FanMask : byte
{
    /** No fan connected */
    Auto_Disconnected = 0x00,
    /** A three pin fan is connected */
    ThreePin = 0x01,
    /** A four pin fan is connected */
    FourPin = 0x02
}

public enum FanDetectionType : byte
{
    /** Auto detect the type of fan which is connected */
    Auto = 0x00,
    /** A three pin fan is connected */
    ThreePin = 0x01,
    /** A four pin fan is connected */
    FourPin = 0x02,
    /** No fan connected */
    Disconnected = 0x03
}

namespace pCUE
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml. Subsystem handlers are split across focused partial
    /// files: MainWindow.Remote.cs (HTTP API, remote client & discovery), MainWindow.Tachometer.cs
    /// (bench tachometers & closed-loop RPM hold), and MainWindow.Updates.cs (auto-update & logon task).
    /// </summary>
    public partial class MainWindow : Window, IRemoteControlTarget, IPwmAcquisitionTarget
    {
        //The Commander PRO HID session. All protocol knowledge lives in the device class; this
        //window only orchestrates UI, polling and the hold loop on top of it.
        readonly CommanderProDevice commander = new CommanderProDevice();
        bool Corsair_Commander_Connected = false;
        CoolingControllersWindow coolingControllersWindow;

        //Background fan-RPM polling (replaces the old UI-thread WinForms timer).
        CancellationTokenSource fanPollCts;
        Task fanPollTask;
        volatile bool fanPollErrorLogged = false;
        //Auto-disconnect once this many poll passes fail back-to-back (a few seconds of dead I/O).
        const int MaxConsecutivePollFailures = 3;

        //fan constants
        public const int FAN_FORCE_THREE_PIN_MODE_ON = 0x01;
        public const int FAN_FORCE_THREE_PIN_MODE_OFF = 0x00;
        public const int FAN_CURVE_POINTS_NUM = 6;
        public const int FAN_CURVE_TEMP_GROUP_EXTERNAL = 255;

        //CPU monitoring via LibreHardwareMonitor (opened once at startup and shared with the
        //cooling controller panel so Ring0 is never torn down underneath CPU telemetry).
        readonly CpuMonitorService cpuMonitor;

        //Timer for CPU Data (instance fields: a second MainWindow must not double-subscribe).
        readonly System.Windows.Forms.Timer CpuDataTimer = new System.Windows.Forms.Timer();

        //Periodic UI refresh: keeps the tachometer panel honest about stale/lost signal locally
        //and surfaces stale remote SSE telemetry before the 15 s inactivity disconnect trips.
        readonly System.Windows.Forms.Timer Set_Min_Max_AVG_timer = new System.Windows.Forms.Timer();

        //Guards the fan numeric<->slider mirror so a rounding asymmetry can never ping-pong.
        bool syncingFanControls;
        bool suppressSyncAlignment;
        bool readingFanModes;

        // USB arrival re-enumeration for the Commander PRO (debounced; auto-connect only).
        bool commanderArrivalSubscribed;
        volatile bool autoConnectEnabled;
        long lastCommanderArrivalTicks;

        // Watchdog: a pool timer that pings the UI thread. If the UI stops answering for 20 s
        // while an acquisition holds hardware, the lease is revoked (the controller parks output
        // at zero on its own worker) instead of leaving a driven fan unsupervised.
        System.Threading.Timer watchdogTimer;
        int lastUiPingTick;
        bool watchdogStallReported;

        //Min/Max/Avg statistics, computed from real values rather than read back out of the UI.
        //9 series: CPU temp/clock/load + six fan channels.
        readonly RunStatSet stats = new RunStatSet(9);
        //Series indices inside the stats bank.
        const int StatCpuTemp = 0, StatCpuClock = 1, StatCpuLoad = 2;
        const int StatFanBase = 3;   // fans 0..5 -> StatFanBase+0..+5

        //Control arrays. Built explicitly from the named fields in the constructor - the old
        //FindLogicalChildren walk depended on XAML declaration order, so reordering the XAML
        //silently scrambled which box was Current and which was Min.
        TextBox[] CPU_array;
        TextBox[] Fan_array;
        NumericUpDownLib.UIntegerUpDown[] Fan_Numeric_Boxes;
        Slider[] Fan_Slider;
        ComboBox[] Fan_Mode_Controls;

        //External bench tachometer: the USB-HID meter (VID 0x1A86 / PID 0xE008) or the RPM Logger
        //optical tachometer, chosen in the Tachometer panel and connected on demand there. When
        //assigned to a fan channel it overrides that fan's displayed RPM with the tach reading; when
        //the tach signal is stale/lost it falls back to the Commander PRO value. Volatile because
        //the poll loop and the UI read it while a source change swaps it on the acquisition actor's
        //thread (see SwitchTachSourceAsync).
        volatile IBenchTachometer bench_tach;
        bool tachSourceSwitching;   //a meter swap is waiting for the acquisition actor
        bool tachSourceShowing;     //the selector is being moved by code, not by the operator
        volatile int tachAssignedChannel = -1;   // -1 = None; 0..5 = Fan #1..#6
        //So the low-battery dialog appears once per connection instead of every 500 ms tick.
        bool tachBatteryWarned = false;
        //Latched copy of the meter's low-battery flag. The flag itself flickers - on the bench it
        //reported LOW at 14:18 and clear again minutes later on the same cell - so following it
        //directly makes the label blink on and off, which is how the first real low battery went
        //unnoticed. Cleared when the meter disconnects, which is what changing the cell does.
        bool tachBatteryLowSeen = false;

        //Keep raw Commander samples separate from the displayed tachometer override. A hold
        //checks the tachometer's freshness at read time, never a republished display timestamp.
        readonly int[] latestFanRpm = new int[6];
        readonly int[] latestCommanderRpm = new int[6];
        DateTime latestFanRpmUtc = DateTime.MinValue;
        readonly object fanRpmLock = new object();

        //Closed-loop RPM hold. The Commander PRO only regulates by RPM on 4-pin/PWM channels;
        //on a 3-pin (DC) channel it offers fixed percent only, so pCUE closes that loop itself.
        FanRpmHoldController rpmHold;
        volatile int holdChannel = -1;   // -1 = None; 0..5 = Fan #1..#6
        PwmAcquisitionController acquisition;
        readonly int[] acquisitionFanModes = new int[6];
        bool restoringAcquisitionMode;
        private bool AcquisitionLeased { get { return acquisition != null && acquisition.IsLeased; } }
        private const string AcquisitionBusy = "An acoustic acquisition owns this fixture. Cancel or release its lease first.";
        private const string TachSwitchPending = "The tachometer source is changing; try again in a moment.";

        //What to open at when the fan is stopped: there is nothing to measure, and nothing to
        //step away from, until it breaks away.
        const int HoldKickStartDuty = 40;
        //Live tunables for the hold loop, editable over the remote API so the controller can be
        //tuned against real hardware without rebuilding and redeploying the app.
        FanHoldConfig holdConfig = new FanHoldConfig();

        //Optional HTTP remote-control server. Off unless enabled on the command line or UI.
        RemoteControlServer remoteServer;
        DiscoveryBeacon discoveryBeacon;

        //The same window can target local hardware or another pCUE instance. The client is pure
        //C# inside pCUE; the PowerShell CLI remains an optional operator tool, never a dependency.
        readonly PcueRemoteClient remoteClient;
        PcueStatusSnapshot lastRemoteSnapshot;
        readonly bool[] remoteSetpointDirty = new bool[6];
        bool remoteSnapshotApplying;
        string localWindowTitle = "pCUE - Cybenetics LTD";
        readonly LocalUiSnapshot localUi = new LocalUiSnapshot();

        bool IsRemoteMode
        {
            get { return Target_Mode_Combo != null && Target_Mode_Combo.SelectedIndex == 1; }
        }

        //In-app updater (HTTPS manifest + sha256 integrity check; never installs on its own).
        //HTTPS/checksum protect integrity; an optional trusted signer pin adds authenticity.
        AppUpdateService updateService;
        System.Windows.Threading.DispatcherTimer automaticUpdateTimer;
        bool updateBusy;
        DateTime nextUpdateCheckUtc = DateTime.MinValue;
        AppUpdateInfo pendingUpdate;
        string pendingInstaller;
        //Set while an update installer is being launched, so Window_Closing skips its
        //"Really close?" prompt - the user has already confirmed the update.
        bool suppressCloseConfirm = false;

        public MainWindow()
        {
            InitializeComponent();

            //Control arrays, explicitly ordered. Index maps (see the XAML):
            //  CPU_array  ed1..ed9   - rows Temp/MHz/Load, columns Current/Min/Max -> [0],[3],[6] are Current
            //  Fan_array  ed10..ed27 - six fan rows x Current/Min/Max             -> [ch*3] is Current
            CPU_array = new[] { ed1, ed2, ed3, ed4, ed5, ed6, ed7, ed8, ed9 };
            Fan_array = new[]
            {
                ed10, ed11, ed12, ed13, ed14, ed15,
                ed16, ed17, ed18, ed19, ed20, ed21,
                ed22, ed23, ed24, ed25, ed26, ed27,
            };
            Fan_Numeric_Boxes = new[] { Fan1_Numeric, Fan2_Numeric, Fan3_Numeric, Fan4_Numeric, Fan5_Numeric, Fan6_Numeric };
            Fan_Slider = new[] { Fan1_Slider, Fan2_Slider, Fan3_Slider, Fan4_Slider, Fan5_Slider, Fan6_Slider };
            Fan_Mode_Controls = new[] { Combo1, Combo2, Combo3, Combo4, Combo5, Combo6 };

            //Read CPU Data
            CpuDataTimer.Tick += new EventHandler(CpuDataTimer_Tick);
            CpuDataTimer.Interval = 500; // specify interval time

            //Periodic tachometer-panel & remote-staleness refresh
            Set_Min_Max_AVG_timer.Tick += new EventHandler(Set_Min_Max_AVG_timer_Tick);
            Set_Min_Max_AVG_timer.Interval = 500; // specify interval time as you want
            Set_Min_Max_AVG_timer.Start();

            // CPU sensors via LibreHardwareMonitor (CPU only - that is all pCUE displays).
            // Requires admin rights, which the app manifest already requests.
            cpuMonitor = new CpuMonitorService();

            //External bench tachometer - created here, opened only when the user clicks Connect.
            bench_tach = CreateTachometer(Properties.Settings.Default.Tach_Source);
            bench_tach.ConnectionChanged += Bench_Tach_ConnectionChanged;
            acquisition = new PwmAcquisitionController(commander, () => bench_tach.ReadAcquisitionSample(),
                fan => fan >= 1 && fan <= 6 &&
                    (Volatile.Read(ref acquisitionFanModes[fan - 1]) == 2 ||
                        Volatile.Read(ref acquisitionFanModes[fan - 1]) == 1 && tachAssignedChannel == fan - 1) &&
                    (rpmHold == null || !rpmHold.IsRunning),
                () => bench_tach.HasExclusiveOwnership, () => tachAssignedChannel + 1,
                configuredDriveMode: fan => fan < 1 || fan > 6 ? null :
                    Volatile.Read(ref acquisitionFanModes[fan - 1]) == 1 ? "dc-percent" :
                    Volatile.Read(ref acquisitionFanModes[fan - 1]) == 2 ? "pwm" : null,
                externalFeedbackSource: () => bench_tach.FeedbackSource);
            //The live RPM readout is refreshed by Update_Tach_Panel() on the 500 ms UI timer, so
            //the panel and the fan column agree on what "fresh" means.

            updateService = new AppUpdateService();

            remoteClient = new PcueRemoteClient();
            remoteClient.SnapshotReceived += RemoteClient_SnapshotReceived;
            remoteClient.ConnectionChanged += RemoteClient_ConnectionChanged;
        }

        #region Main Window Functions
        //Window Functions
        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            //Show the build-stamped file version (its revision bumps on every build) in the title
            try
            {
                string fileVersion = System.Diagnostics.FileVersionInfo
                    .GetVersionInfo(System.Reflection.Assembly.GetExecutingAssembly().Location)
                    .FileVersion;
                this.Title = "pCUE - Cybenetics LTD - v." + fileVersion;
                localWindowTitle = this.Title;
            }
            catch (Exception ex) { Debug.WriteLine("pCUE: could not read file version: " + ex.Message); }

            if (Properties.Settings.Default.AutoStart1)
            { autostartCheckBox.IsChecked = true; }

            if (Properties.Settings.Default.AVG_Values)
            { AVG_values.IsChecked = true; }

            StartRemoteControlIfRequested();

            Remote_Client_Host_Box.Text = Properties.Settings.Default.Remote_Client_Host ?? "";
            Remote_Client_Port_Box.Text = Properties.Settings.Default.Remote_Client_Port.ToString();
            Target_Mode_Combo.SelectedIndex = 0;   //always start safe: local control is explicit
            ApplyTargetModeUi();

            //Opt-in auto-connect. Deliberately NOT the default: opening the Commander also kills
            //the iCUE services, which would be a rude thing to do unasked on every launch. It earns
            //its place on a test bench, where an auto-update restart otherwise leaves the hardware
            //disconnected until somebody walks over and clicks two buttons.
            ShowTachSource(LocalTachSource);
            Tacho_Adjust_CheckBox.IsChecked = Properties.Settings.Default.Tacho_Adjust;
            autoConnectEnabled = Properties.Settings.Default.Auto_Connect;
            Auto_Connect_CheckBox.IsChecked = Properties.Settings.Default.Auto_Connect;
            if (Properties.Settings.Default.Auto_Connect)
            {
                //After the window is up, so a failure dialog cannot block loading.
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    try
                    {
                        AppLog.Info("Auto-connect: opening Commander PRO and tachometer.");
                        if (!Corsair_Commander_Connected && !TryOpenCommander(false, out string openErr) && !string.IsNullOrEmpty(openErr))
                            AppLog.Warn("Auto-connect Commander: " + openErr);
                        if (bench_tach != null && !bench_tach.IsConnected) bench_tach.Connect();
                    }
                    catch (Exception ex)
                    {
                        //A missing tachometer is normal, so log it rather than nagging on start-up.
                        AppLog.Warn("Auto-connect: " + ex.Message);
                    }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }

            //Checks and installs run after the window loads, with idle control/recovery guards.
            Update_On_Start_CheckBox.IsChecked = Properties.Settings.Default.Update_Check_On_Start;
            automaticUpdateTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            automaticUpdateTimer.Tick += async (_, __) =>
            {
                if (!Properties.Settings.Default.Update_Check_On_Start || updateBusy) return;
                if (pendingUpdate != null && CanInstallCoolingUpdate) await RunUpdateCheck(false);
                else if (DateTime.UtcNow >= nextUpdateCheckUtc) await RunUpdateCheck(false);
            };
            automaticUpdateTimer.Start();

            // USB re-enumeration: a Commander unplugged and re-plugged while the app runs fires
            // HidSharp's device-list change; with auto-connect on, retry the open (debounced).
            // Without auto-connect nothing happens - opening also kills iCUE services, which stays
            // an explicit user action.
            try
            {
                HidSharp.DeviceList.Local.Changed += CommanderDeviceListChanged;
                commanderArrivalSubscribed = true;
            }
            catch (Exception ex) { Debug.WriteLine("pCUE: Commander arrival subscription failed: " + ex.Message); }

            // Watchdog last: it references only thread-safe state.
            lastUiPingTick = Environment.TickCount;
            watchdogTimer = new System.Threading.Timer(WatchdogTick, null, 5000, 5000);
        }

        private void WatchdogTick(object _)
        {
            try
            {
                if (Dispatcher == null || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                try { Dispatcher.BeginInvoke(new Action(delegate { lastUiPingTick = Environment.TickCount; })); }
                catch { return; }
                int idleMs = unchecked(Environment.TickCount - lastUiPingTick);
                if (idleMs < 0 || idleMs <= 20000) { watchdogStallReported = false; return; }
                if (watchdogStallReported) return;
                watchdogStallReported = true;
                AppLog.Error("Watchdog: UI thread unresponsive for " + (idleMs / 1000) +
                    "s." + (AcquisitionLeased ? " Revoking acquisition to park output at zero." : ""));
                if (AcquisitionLeased)
                {
                    try
                    {
                        var revoke = acquisition.RevokeAsync("Watchdog: UI thread stall.");
                        revoke.ContinueWith(t =>
                        {
                            if (t.IsFaulted)
                                AppLog.Warn("Watchdog revoke failed: " + t.Exception.GetBaseException().Message);
                        }, TaskScheduler.Default);
                    }
                    catch (Exception ex) { AppLog.Warn("Watchdog revoke failed: " + ex.Message); }
                }
            }
            catch { }
        }

        private void CommanderDeviceListChanged(object sender, HidSharp.DeviceListChangedEventArgs e)
        {
            try
            {
                // Runs on HidSharp's notification thread: snapshot cheaply without blocking on UI Invoke.
                if (Corsair_Commander_Connected || AcquisitionLeased || !autoConnectEnabled) return;
                if (Dispatcher == null || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                long now = Stopwatch.GetTimestamp();
                long prev = Interlocked.Read(ref lastCommanderArrivalTicks);
                if (prev != 0 && ((now - prev) * 1000.0 / Stopwatch.Frequency) < 5000.0) return;
                Interlocked.Exchange(ref lastCommanderArrivalTicks, now);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    try
                    {
                        if (Corsair_Commander_Connected || AcquisitionLeased || IsRemoteMode) return;
                        if (Auto_Connect_CheckBox.IsChecked != true) return;
                        AppLog.Info("USB device change: retrying Commander PRO open (auto-connect).");
                        if (!TryOpenCommander(false, out string openErr) && !string.IsNullOrEmpty(openErr))
                            AppLog.Warn("Auto-reconnect on USB arrival: " + openErr);
                    }
                    catch (Exception ex) { AppLog.Warn("Auto-reconnect on USB arrival failed: " + ex.Message); }
                }));
            }
            catch { }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            try { CpuDataTimer.Stop(); } catch { }
            try { CpuDataTimer.Tick -= CpuDataTimer_Tick; } catch { }
            try { Set_Min_Max_AVG_timer.Stop(); } catch { }
            try { Set_Min_Max_AVG_timer.Tick -= Set_Min_Max_AVG_timer_Tick; } catch { }
            if (commanderArrivalSubscribed)
            {
                try { HidSharp.DeviceList.Local.Changed -= CommanderDeviceListChanged; } catch { }
                commanderArrivalSubscribed = false;
            }
            try { watchdogTimer?.Dispose(); watchdogTimer = null; } catch { }

            //stop the closed-loop hold before the HID stream goes away
            StopRpmHold("application closing");
            acquisition?.Dispose();

            //stop background fan polling and release the HID stream
            Corsair_Commander_Connected = false;
            StopFanPolling();
            commander.Disconnect();

            //release the LibreHardwareMonitor session (unloads its kernel driver)
            try { cpuMonitor?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: LibreHardwareMonitor close failed: " + ex.Message); }

            //release the external bench tachometer (stops its read thread, closes the HID stream)
            try { bench_tach?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: tach dispose failed: " + ex.Message); }

            automaticUpdateTimer?.Stop();
            try { updateService?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: update service dispose failed: " + ex.Message); }

            try { remoteServer?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: remote server dispose failed: " + ex.Message); }

            try { discoveryBeacon?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: discovery beacon dispose failed: " + ex.Message); }

            try { remoteClient?.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: remote client dispose failed: " + ex.Message); }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (coolingControllersWindow != null) { e.Cancel = true; SetStatus("Close the cooling controller panel after restoring its outputs.", UpdateAlertBrush); return; }
            //An update install already asked for confirmation - do not ask a second time.
            if (suppressCloseConfirm)
            {
                try { CpuDataTimer.Stop(); } catch { }
                return;
            }

            // Closing leaves the fans at their last commanded duty (the Commander keeps driving
            // them); this prompt is about the window, not a power-off.
            MessageBoxResult result = MessageBox.Show(
                "Really close? Fans keep their current setting.",
                "Warning", MessageBoxButton.YesNo);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
            }
            else
            {
                try { CpuDataTimer.Stop(); } catch { }
            }
        }
        #endregion

        private void Set_Min_Max_AVG_timer_Tick(object sender, EventArgs e)
        {
            //The Min/Max/Avg figures are now maintained where each value is produced; this timer
            //keeps the bench-tachometer readout honest locally and surfaces stale SSE telemetry
            //in remote mode before the 15 s inactivity disconnect trips.
            if (!IsRemoteMode) Update_Tach_Panel();
            else UpdateRemoteStalenessUi();
        }

        //Shows the running average of each fan in its own column (ed28..ed33)
        private void Set_Fan_Average_Column()
        {
            TextBox[] avg = { ed28, ed29, ed30, ed31, ed32, ed33 };
            for (int ch = 0; ch < 6; ch++)
                avg[ch].Text = Math.Round(stats.Average(StatFanBase + ch)).ToString();
        }

        #region Commander Pro Functions
        // ---- Background fan-RPM polling --------------------------------------------------
        // Fan speeds used to be read on a WinForms (UI-thread) timer, so a slow or stalled HID
        // transfer froze the whole window. We now poll on a background task; every HID access is
        // serialized inside CommanderProDevice, and only the final RPM values are marshalled
        // onto the UI thread.

        //Start the background poll loop. Safe to call repeatedly (it stops any previous loop).
        private void StartFanPolling()
        {
            StopFanPolling();
            fanPollErrorLogged = false;
            fanPollCts = new CancellationTokenSource();
            CancellationToken token = fanPollCts.Token;
            fanPollTask = Task.Run(() => FanPollLoop(token));
        }

        //Stop the background poll loop cleanly. Cancellation only - never blocks the UI thread.
        private void StopFanPolling()
        {
            CancellationTokenSource cts = fanPollCts;
            Task task = fanPollTask;
            fanPollCts = null;
            fanPollTask = null;

            if (cts == null) return;

            try { cts.Cancel(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: StopFanPolling cancel failed: " + ex.Message); }

            //Dispose the token source only once the loop has actually finished using it.
            if (task != null) { task.ContinueWith(_ => { try { cts.Dispose(); } catch { } }); }
            else { try { cts.Dispose(); } catch { } }
        }

        //The background loop. One pass runs at a time, so overlapping poll cycles are impossible.
        private async Task FanPollLoop(CancellationToken token)
        {
            int consecutivePollFailures = 0;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    if (Corsair_Commander_Connected)
                    {
                        int[] rpms = new int[6];

                        try
                        {
                            string fan_mask = commander.ReadFanMask();   //e.g. "011000"

                            for (int ch = 0; (ch < 6) && (ch < fan_mask.Length); ch++)
                            {
                                token.ThrowIfCancellationRequested();

                                char y = fan_mask[ch];
                                //'1' = 3-pin, '2' = 4-pin => active; anything else => inactive
                                rpms[ch] = ((y == '1') || (y == '2')) ? commander.ReadFanRpm(ch) : 0;
                            }

                            fanPollErrorLogged = false;
                            consecutivePollFailures = 0;

                            lock (fanRpmLock)
                            {
                                Array.Copy(rpms, latestCommanderRpm, 6);
                                latestFanRpmUtc = DateTime.UtcNow;
                            }

                            //External bench tachometer override: for the assigned fan, replace the
                            //Commander PRO reading with the tach's RPM when it is fresh; if the tach
                            //signal is stale/lost (ReadRpm() == null) keep the Commander value.
                            int tachCh = tachAssignedChannel;
                            IBenchTachometer tach = bench_tach;
                            if (tachCh >= 0 && tachCh < 6 && tach != null && tach.IsConnected)
                            {
                                double? tachRpm = tach.ReadRpm();
                                if (tachRpm.HasValue) rpms[tachCh] = (int)Math.Round(tachRpm.Value);
                            }

                            //Publish the displayed values (post-tach-override) for the fan columns and
                            //the status reply. The RPM hold does not read these: it reads the meter
                            //directly and falls back to latestCommanderRpm.
                            lock (fanRpmLock)
                            {
                                Array.Copy(rpms, latestFanRpm, 6);
                            }

                            if (!token.IsCancellationRequested)
                            {
                                int[] snapshot = rpms;
                                //fire-and-forget UI marshal; the discard documents we don't await it
                                try { _ = Dispatcher.BeginInvoke(new Action(() => UpdateFanRpmUi(snapshot))); }
                                catch (Exception ex) { Debug.WriteLine("pCUE: fan UI dispatch failed: " + ex.Message); }
                            }
                        }
                        catch (OperationCanceledException) { break; }
                        catch (Exception ex)
                        {
                            //Log once per failure streak so a disconnected/stalled device does
                            //not spam the debug output every 500 ms.
                            if (!fanPollErrorLogged)
                            {
                                Debug.WriteLine("pCUE: HID fan poll failed: " + ex.Message);
                                fanPollErrorLogged = true;
                            }

                            consecutivePollFailures++;
                            if (consecutivePollFailures >= MaxConsecutivePollFailures)
                            {
                                Debug.WriteLine("pCUE: " + consecutivePollFailures +
                                    " consecutive HID poll failures - auto-disconnecting Commander Pro.");

                                //Hand the teardown to the UI thread; never wait on this task from here.
                                if (Corsair_Commander_Connected)
                                {
                                    try
                                    {
                                        _ = Dispatcher.BeginInvoke(new Action(() =>
                                            DisconnectCommanderPro("● Connection lost (HID errors)", System.Windows.Media.Brushes.OrangeRed)));
                                    }
                                    catch (Exception ex2) { Debug.WriteLine("pCUE: auto-disconnect dispatch failed: " + ex2.Message); }
                                }
                                break;   //stop polling now; cleanup finishes on the UI thread
                            }
                        }
                    }

                    try { await Task.Delay(500, token); }
                    catch (OperationCanceledException) { break; }
                }
            }
            catch (OperationCanceledException) { /* normal shutdown */ }
            catch (Exception ex) { Debug.WriteLine("pCUE: fan poll loop crashed: " + ex.Message); }
        }

        //Push the freshly polled RPMs onto the read-out text boxes. Runs on the UI thread.
        //Inactive/disconnected channels are cleared to "0" so stale RPMs never linger, and each
        //non-zero reading feeds that fan's Min/Max/Avg statistics at the moment it is produced.
        //In remote mode the local poller keeps running but must not feed local stats: Reset only
        //resets the remote side, so invisible accumulation would surface on return to This PC.
        private void UpdateFanRpmUi(int[] rpms)
        {
            if (rpms == null) return;

            for (int ch = 0; ch < 6; ch++)
            {
                int idx = ch * 3;                     // channel -> "Current" index in Fan_array (0,3,6,9,12,15)
                if (idx + 2 >= Fan_array.Length) continue;
                if (!IsRemoteMode)
                {
                    stats.Add(StatFanBase + ch, rpms[ch]);
                    Fan_array[idx].Text = rpms[ch].ToString();
                }
            }

            //Keep collecting the local session while another pCUE is on screen, but never let its
            //poller overwrite the remote readouts. Switching back reveals the accumulated values.
            if (IsRemoteMode) return;
            Set_Fan_Average_Column();
            RenderFanMinMaxColumns();
        }

        //Single safe teardown for the Commander Pro connection + UI reset. MUST run on the UI
        //thread. Shared by manual disconnect, connect-failure cleanup and the automatic
        //disconnect that fires after repeated poll failures. Idempotent and null-safe.
        //The acquisition revoke is fire-and-forget: awaiting it here would block the UI thread
        //it needs to complete on (GetAwaiter().GetResult() deadlocked exactly this path).
        private void DisconnectCommanderPro(string statusText, System.Windows.Media.Brush statusBrush)
        {
            StopRpmHold("Commander disconnected");   //the loop has no actuator without the device
            Corsair_Commander_Connected = false;
            StopFanPolling();   //cancellation only - never waits on the poll task

            if (AcquisitionLeased)
            {
                // Revoke asynchronously so the UI thread never deadlocks waiting on the actor,
                // then disconnect the Commander once the actor has released hardware ownership.
                try
                {
                    var revoke = acquisition.RevokeAsync("Commander disconnect requested.");
                    revoke.ContinueWith(t =>
                    {
                        if (t.IsFaulted)
                            AppLog.Warn("Acquisition revoke on disconnect failed: " + t.Exception.GetBaseException().Message);
                        try { commander.Disconnect(); }
                        catch (Exception ex) { AppLog.Warn("Commander disconnect after revoke failed: " + ex.Message); }
                    }, TaskScheduler.Default);
                }
                catch (Exception ex) { AppLog.Warn("Acquisition revoke on disconnect failed: " + ex.Message); }
            }
            else
            {
                try { commander.Disconnect(); }   //nulls + closes the stream, interrupting any blocked read
                catch (InvalidOperationException ex) { AppLog.Warn("Commander disconnect deferred: " + ex.Message); }
            }

            if (IsRemoteMode) return; //the remote target owns the visible controls for now

            //reset the UI to the disconnected state
            Open_Corsair_Commander.Content = "Open";
            foreach (TextBox box in Fan_array) { box.Text = "0000"; }
            SetStatus(statusText, statusBrush);
        }

        //Updates the connection status label. Must be called on the UI thread.
        private void SetStatus(string text, System.Windows.Media.Brush brush)
        {
            Status_Label.Text = text;
            Status_Label.Foreground = brush;
        }

        // ---- Commander PRO wrappers -------------------------------------------------------
        // The protocol itself lives in CommanderProDevice. What remains here is orchestration:
        // keeping the UI in step and surfacing what the device says - including a REJECTION,
        // which the status byte reports and which used to be silently dropped.

        private void Commander_Pro_READ_FAN_MODEs()
        {
            string fan_mask = commander.ReadFanMask(); //px. 011000

            readingFanModes = true;
            try
            {
                for (int j = 0; j < fan_mask.Length && j < Fan_Mode_Controls.Length; j++)
                {
                    char y = fan_mask[j];
                    int idx = -1;
                    switch (y)
                    {
                        case '0': idx = (int)FanMask.Auto_Disconnected; break;
                        case '1': idx = (int)FanMask.ThreePin; break;
                        case '2': idx = (int)FanMask.FourPin; break;
                    }
                    if (idx >= 0)
                    {
                        Fan_Mode_Controls[j].SelectedIndex = idx;
                        Volatile.Write(ref acquisitionFanModes[j], idx);
                        Volatile.Write(ref fanModeWriteOk[j], true);
                    }
                }
            }
            finally { readingFanModes = false; }
        }

        //Set the fan mode (the drop-down's SelectionChanged handler).
        //Records each channel's last mode-write outcome so the remote API can report a rejection
        //to ITS caller too (the write itself happens inside the SelectionChanged event).
        //Elements are accessed via Volatile.Read/Write: written on the UI thread, read on HTTP workers.
        readonly bool[] fanModeWriteOk = new bool[6];

        private async void Commander_Pro_Set_Fan_Connection_Mode(object sender, SelectionChangedEventArgs e)
        {
            if (remoteSnapshotApplying || readingFanModes) return;

            if (IsRemoteMode)
            {
                int remoteFan = Array.IndexOf(Fan_Mode_Controls, sender as ComboBox);
                if (remoteFan < 0) return;
                if (!remoteClient.IsConnected)
                {
                    SetRemoteClientError("Remote pCUE is not connected.");
                    return;
                }
                string[] modes = { "auto", "3pin", "4pin", "disconnect" };
                int selected = Fan_Mode_Controls[remoteFan].SelectedIndex;
                if (selected < 0 || selected >= modes.Length) return;
                ShowRemoteActionResult(await remoteClient.SetFanModeAsync(remoteFan + 1, modes[selected]),
                                       "Fan " + (remoteFan + 1) + " mode accepted");
                return;
            }

            if (Corsair_Commander_Connected != true) return;

            String nam = ((ComboBox)sender).Name;
            int selected_fan = -1;

            for (int i = 0; i < 6; ++i)
            {
                if (Fan_Mode_Controls[i].Name == nam)
                {
                    selected_fan = i;
                    break;
                }
            }
            if (selected_fan < 0) return;
            ApplyLocalFanModeSelection(selected_fan);
        }

        private bool ApplyLocalFanModeSelection(int selected_fan)
        {
            FanDetectionType type;
            switch (Fan_Mode_Controls[selected_fan].SelectedIndex)
            {
                case 1: type = FanDetectionType.ThreePin; break;
                case 2: type = FanDetectionType.FourPin; break;
                case 3: type = FanDetectionType.Disconnected; break;
                default: type = FanDetectionType.Auto; break;
            }

            if (AcquisitionLeased)
            {
                if (!restoringAcquisitionMode)
                {
                    restoringAcquisitionMode = true;
                    try { Fan_Mode_Controls[selected_fan].SelectedIndex = Volatile.Read(ref acquisitionFanModes[selected_fan]); }
                    finally { restoringAcquisitionMode = false; }
                    SetStatus(AcquisitionBusy, UpdateAlertBrush);
                }
                return false;
            }
            if (selected_fan == holdChannel) StopRpmHold("fan mode changed");
            bool modeOk = commander.WriteFanDetectionType(selected_fan, type);
            Volatile.Write(ref fanModeWriteOk[selected_fan], modeOk);
            if (modeOk) Volatile.Write(ref acquisitionFanModes[selected_fan], (int)type);
            if (!modeOk)
            {
                SetStatus("● Fan " + (selected_fan + 1) + ": mode change rejected by device",
                          System.Windows.Media.Brushes.Orange);
            }
            return modeOk;
        }

        //Set The Fan Speed (fixed RPM target). Returns false when the DEVICE rejected it -
        //which is what happens when an RPM target is sent to a 3-pin/DC channel.
        private bool Commander_Pro_Set_Fan_Speed(int fan_channel, int fan_speed)
        {
            if (Corsair_Commander_Connected != true) return false;
            return commander.WriteFanSpeed(fan_channel, fan_speed);
        }

        //Set The Fan Power (duty %). Returns false when the DEVICE rejected it.
        private bool Commander_Pro_Set_Fan_Power(int fan_channel, int fan_power)
        {
            if (Corsair_Commander_Connected != true) return false;
            return commander.WriteFanPower(fan_channel, fan_power);
        }

        private void Cooling_Controllers_Click(object sender, RoutedEventArgs e)
        {
            if (IsRemoteMode || Corsair_Commander_Connected || AcquisitionLeased)
            {
                SetStatus("Use This PC and close Commander PRO / release acquisition before opening cooling controllers.", UpdateAlertBrush); return;
            }
            try { coolingControllersWindow = new CoolingControllersWindow(cpuMonitor.Computer) { Owner = this }; coolingControllersWindow.ShowDialog(); }
            finally { coolingControllersWindow = null; }
        }

        private async void Open_Corsair_Commander_Click(object sender, RoutedEventArgs e)
        {
            if (coolingControllersWindow != null) { SetStatus("Close the cooling controller panel before opening Commander PRO.", UpdateAlertBrush); return; }
            if (AcquisitionLeased) { SetStatus(AcquisitionBusy, UpdateAlertBrush); return; }
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                bool open = Open_Corsair_Commander.Content.ToString() == "Open";
                ShowRemoteActionResult(await remoteClient.SetCommanderOpenAsync(open),
                                       open ? "Remote Commander opened" : "Remote Commander closed");
                return;
            }

            if (Open_Corsair_Commander.Content.ToString() == "Open")
            {
                TryOpenCommander(true, out _);
            }
            else if (Open_Corsair_Commander.Content.ToString() == "Close")
            {
                DisconnectCommanderPro("● Disconnected", System.Windows.Media.Brushes.Gainsboro);   //shared teardown + UI reset
            }
        }

        private bool TryOpenCommander(bool showDialog, out string error)
        {
            error = null;
            if (coolingControllersWindow != null)
            {
                error = "Close the cooling controller panel before opening Commander PRO.";
                SetStatus(error, UpdateAlertBrush);
                return false;
            }
            if (AcquisitionLeased)
            {
                error = AcquisitionBusy;
                SetStatus(error, UpdateAlertBrush);
                return false;
            }

            try
            {
                //kill iCUE services because it messes with the readings
                Kill_iCUE_Function();

                //open the Commander PRO session (throws with an operator-readable reason)
                commander.Connect();

                Open_Corsair_Commander.Content = "Close";
                Corsair_Commander_Connected = true;

                Commander_SN.Text = commander.FirmwareVersion;

                Commander_Pro_READ_FAN_MODEs();

                //show speed at first
                for (int i = 0; i < 6; ++i)
                {
                    uint rpm = (uint)commander.ReadFanRpm(i);
                    Fan_Numeric_Boxes[i].Value = rpm;
                    Fan_Slider[i].Value = rpm;
                }

                //start polling the fans on a background task
                StartFanPolling();
                SetStatus("● Connected", System.Windows.Media.Brushes.Lime);
                return true;
            }
            catch (CommanderProOpenException ex)
            {
                error = ex.Message;
                //Same two outcomes the Open button has always reported (never pop modal dialogs for headless remote/auto callers).
                if (showDialog)
                {
                    MessageBox.Show(ex.DeviceFound
                        ? "Cannot open Commander Pro!"
                        : "Cannot open Commander Pro! Is it connected?");
                }
                DisconnectCommanderPro(ex.DeviceFound ? "● Wrong device" : "● Device not found",
                                       System.Windows.Media.Brushes.Orange);
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                if (showDialog) MessageBox.Show("Cannot open Commander Pro! Is it connected?");
                DisconnectCommanderPro("● Device not found", System.Windows.Media.Brushes.Orange);   //shared teardown + UI reset
                return false;
            }
        }
        #endregion

        #region CPU data (LibreHardwareMonitor)
        private void CpuDataTimer_Tick(object sender, EventArgs e)
        {
            cpuMonitor?.TryPollAsync(OnCpuSample);
        }

        private void OnCpuSample(CpuReading reading)
        {
            //Feed the statistics where the values are produced, then render Min/Max (or AVG).
            stats.Add(StatCpuTemp, reading.Temperature);
            stats.Add(StatCpuClock, reading.Clock);
            stats.Add(StatCpuLoad, reading.Load);

            string tempText = reading.Temperature.ToString("0.0");
            string clockText = reading.Clock.ToString("N1");
            string loadText = reading.Load.ToString("N1");
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    try
                    {
                        if (IsRemoteMode) return;
                        CPU_array[0].Text = tempText;
                        CPU_array[3].Text = clockText;
                        CPU_array[6].Text = loadText;
                        RenderCpuMinMaxColumns();
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("pCUE: CPU UI update failed: " + ex.Message);
                    }
                }));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: CPU UI dispatch failed: " + ex.Message);
            }
        }
        #endregion

        #region App Kill functions
        private async void Kill_iCUE_services_Click(object sender, RoutedEventArgs e)
        {
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.KillIcueAsync(), "Remote iCUE services stopped");
                return;
            }
            Kill_iCUE_Function();
        }

        private void Kill_iCUE_Function()
        {
            // Match by exact process name only; never by path. Runs elevated, so a same-named
            // binary anywhere would be killed - the names below are Corsair-specific services.
            string[] targets = { "CueLLAccessService", "Corsair.Service.CpuIdRemote64",
                "Corsair.Service.CpuIdRemote", "Corsair.Service.DisplayAdapter", "Corsair.Service" };
            foreach (System.Diagnostics.Process pr in System.Diagnostics.Process.GetProcesses())
            {
                bool match = false;
                try { match = Array.IndexOf(targets, pr.ProcessName) >= 0; }
                catch { try { pr.Dispose(); } catch { } continue; }
                if (!match) { try { pr.Dispose(); } catch { } continue; }
                try
                {
                    pr.Kill();
                    pr.WaitForExit(5000);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Could not stop " + pr.ProcessName + ": " + ex.Message);
                }
                finally { try { pr.Dispose(); } catch { } }
            }
        }
        #endregion

        #region Min/Max/Avg statistics
        /// <summary>Formats a stat the way the Current column formats it, so Min/Max match.</summary>
        private string FormatStat(int series, double value)
        {
            switch (series)
            {
                case StatCpuTemp: return value.ToString("0.0");
                case StatCpuClock: return value.ToString("N1");
                case StatCpuLoad: return value.ToString("N1");
                default: return Math.Round(value).ToString();   // fan RPMs are integers
            }
        }

        //CPU row: middle box shows the real Min, or the running average when "Average Values" is
        //ticked (that checkbox only ever affected the CPU row - fans have their own Avg column).
        private void RenderCpuMinMaxColumns()
        {
            bool showAvg = AVG_values.IsChecked == true;
            CPU_array[1].Text = showAvg
                ? stats.Average(StatCpuTemp).ToString("0.#")
                : FormatStat(StatCpuTemp, stats.Min(StatCpuTemp));
            CPU_array[2].Text = FormatStat(StatCpuTemp, stats.Max(StatCpuTemp));

            CPU_array[4].Text = showAvg
                ? stats.Average(StatCpuClock).ToString("0.#")
                : FormatStat(StatCpuClock, stats.Min(StatCpuClock));
            CPU_array[5].Text = FormatStat(StatCpuClock, stats.Max(StatCpuClock));

            CPU_array[7].Text = showAvg
                ? stats.Average(StatCpuLoad).ToString("0.#")
                : FormatStat(StatCpuLoad, stats.Min(StatCpuLoad));
            CPU_array[8].Text = FormatStat(StatCpuLoad, stats.Max(StatCpuLoad));
        }

        //Fan rows: Min/Max always hold the real extremes (a 0 means "no sample" and never moves
        //them - RunStat.Add enforces that), and the dedicated Avg column is refreshed alongside.
        private void RenderFanMinMaxColumns()
        {
            for (int ch = 0; ch < 6; ch++)
            {
                Fan_array[ch * 3 + 1].Text = FormatStat(StatFanBase + ch, stats.Min(StatFanBase + ch));
                Fan_array[ch * 3 + 2].Text = FormatStat(StatFanBase + ch, stats.Max(StatFanBase + ch));
            }
            Set_Fan_Average_Column();
        }

        //initialize all counters and AVG/Overall values
        public void Initialize_all_values()
        {
            stats.Reset();
        }
        #endregion

        #region Fan Setpoint & General UI Handlers
        private void Fan_Numeric_ValueChanged(object sender, RoutedPropertyChangedEventArgs<uint> e)
        {
            if (syncingFanControls || Fan_Numeric_Boxes == null) return;
            syncingFanControls = true;
            try
            {
                int changed = Array.IndexOf(Fan_Numeric_Boxes, sender as NumericUpDownLib.UIntegerUpDown);
                if (changed < 0) return;
                bool all = !remoteSnapshotApplying && Sync_Fans_CheckBox.IsChecked == true;
                MirrorFanSetpoint(changed, Fan_Numeric_Boxes[changed].Value, all);
                MarkRemoteSetpointsDirty(changed, all);
            }
            finally { syncingFanControls = false; }
        }

        private void Fan_Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (syncingFanControls || Fan_Slider == null) return;
            syncingFanControls = true;
            try
            {
                int changed = Array.IndexOf(Fan_Slider, sender as Slider);
                if (changed < 0) return;
                bool all = !remoteSnapshotApplying && Sync_Fans_CheckBox.IsChecked == true;
                uint value = Convert.ToUInt32(Fan_Slider[changed].Value);
                MirrorFanSetpoint(changed, value, all);
                MarkRemoteSetpointsDirty(changed, all);
            }
            finally { syncingFanControls = false; }
        }

        private void MirrorFanSetpoint(int changed, uint value, bool all)
        {
            int first = all ? 0 : changed;
            int last = all ? Fan_Numeric_Boxes.Length : changed + 1;
            for (int i = first; i < last; i++)
            {
                Fan_Numeric_Boxes[i].Value = value;
                Fan_Slider[i].Value = value;
            }
        }

        private void MarkRemoteSetpointsDirty(int changed, bool all)
        {
            if (remoteSnapshotApplying || !IsRemoteMode) return;
            if (all)
            {
                for (int i = 0; i < remoteSetpointDirty.Length; i++) remoteSetpointDirty[i] = true;
            }
            else remoteSetpointDirty[changed] = true;
        }

        private void Sync_Fans_Changed(object sender, RoutedEventArgs e)
        {
            if (Fan_Numeric_Boxes == null || remoteSnapshotApplying || suppressSyncAlignment ||
                Sync_Fans_CheckBox.IsChecked != true) return;
            syncingFanControls = true;
            try
            {
                MirrorFanSetpoint(0, Fan_Numeric_Boxes[0].Value, true);
                MarkRemoteSetpointsDirty(0, true);
            }
            finally { syncingFanControls = false; }
        }

        //for the Average Values CheckBox
        private async void Average_Values(object sender, RoutedEventArgs e)
        {
            if (remoteSnapshotApplying) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                bool remoteAverage = AVG_values.IsChecked == true;
                CPU_box.Header = remoteAverage ? "CPU Current/AVG/Max" : "CPU Current/Min/Max";
                ShowRemoteActionResult(await remoteClient.SetAverageValuesAsync(remoteAverage));
                return;
            }

            if (AVG_values.IsChecked == true)
            {
                CPU_box.Header = "CPU Current/AVG/Max";
                Properties.Settings.Default.AVG_Values = true;
                Properties.Settings.Default.Save();
            }
            else
            {
                CPU_box.Header = "CPU Current/Min/Max";
                Properties.Settings.Default.AVG_Values = false;
                Properties.Settings.Default.Save();
            }
            RenderCpuMinMaxColumns();   //swap the middle column immediately, not on the next sample
        }

        private async void Reset_Button_Click(object sender, RoutedEventArgs e)
        {
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.ResetStatsAsync(), "Remote statistics reset");
                return;
            }
            Reset_function();
        }

        private void Reset_function()
        {
            foreach (TextBox box in Fan_array)
            {
                box.Text = "0000";
            }

            for (int i = 0; i < 9; i++)
            {
                if ((i >= 3) && (i < 6))
                { CPU_array[i].Text = "0000"; }
                else { CPU_array[i].Text = "00.00"; }
            }
            //for the AVG values
            Initialize_all_values();
            Set_Fan_Average_Column();   //the Avg column is not part of Fan_array - clear it too
        }

        private async void Set_Fan_Speed_Click(object sender, RoutedEventArgs e)
        {
            if (AcquisitionLeased) { SetStatus(AcquisitionBusy, UpdateAlertBrush); return; }
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                int[] setpoints = Fan_Numeric_Boxes.Select(box => (int)box.Value).ToArray();
                PcueApiActionResponse response = await remoteClient.ApplyFanSetpointsAsync(setpoints);
                if (response != null && response.ok)
                    Array.Clear(remoteSetpointDirty, 0, remoteSetpointDirty.Length);
                ShowRemoteActionResult(response, "Remote fan setpoints accepted");
                return;
            }

            //Checked here, not per-fan: the wrappers' false means "the DEVICE refused", and a
            //pre-connect click would otherwise report all six fans as rejected.
            if (!Corsair_Commander_Connected)
            {
                SetStatus("● Commander PRO not connected", System.Windows.Media.Brushes.Orange);
                return;
            }

            //Any running loop is superseded by this press - either it is restarted below with the
            //newly typed target, or the user has switched that fan back to plain duty.
            StopRpmHold("Set Speed pressed");

            var rejected = new List<string>();
            for (int i = 0; i <= 5; i++)
            {
                if (!Set_Fan_Speed_Function_Commander_Pro(i)) rejected.Add("fan " + (i + 1));
            }

            //The status byte now matters: a rejection means the DEVICE said no - typically a
            //fixed-RPM target on a 3-pin/DC channel, which its firmware does not support. That
            //used to look identical to success and cost bench time.
            if (rejected.Count > 0)
            {
                SetStatus("● Rejected by device: " + string.Join(", ", rejected) +
                          " (RPM targets need a 4-pin/PWM channel)",
                          System.Windows.Media.Brushes.Orange);
            }
        }

        //With this function I am able to set the fans separately, either with speed or power.
        //Returns false when the device rejected the command.
        private bool Set_Fan_Speed_Function_Commander_Pro(int fan)
        {
            int fan_speed = (int)Fan_Numeric_Boxes[fan].Value;

            if (fan_speed <= 100) //Gia to Power
            {
                //0 is a real command here: it drives the channel to 0% duty (fan stop).
                return Commander_Pro_Set_Fan_Power(fan, fan_speed);
            }
            else if (fan_speed > 100) //Gia to Speed
            {
                //"Adjust fan speed from Tacho" ticked, and this is the fan the tachometer is on:
                //hold the typed RPM with the software loop instead of asking the Commander,
                //which cannot regulate by RPM without a tach signal of its own.
                //True either way - StartRpmHold reports its own refusal reasons in the hold
                //status line, and they must not be mislabelled as device rejections.
                if (Tacho_Adjust_CheckBox.IsChecked == true && fan == tachAssignedChannel)
                {
                    StartRpmHold(fan, fan_speed);
                    return true;
                }
                else
                {
                    return Commander_Pro_Set_Fan_Speed(fan, fan_speed);
                }
            }

            return true;   // unreachable: UIntegerUpDown cannot go below 0
        }

        private void Help_Button_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var help = new HelpWindow { Owner = this };
                help.ShowDialog();
            }
            catch (Exception ex)
            {
                AppLog.Warn("Could not open the help window: " + ex.Message);
            }
        }

        private async void Auto_Connect_Changed(object sender, RoutedEventArgs e)
        {
            if (remoteSnapshotApplying) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.SetAutoConnectAsync(Auto_Connect_CheckBox.IsChecked == true));
                return;
            }

            autoConnectEnabled = Auto_Connect_CheckBox.IsChecked == true;
            Properties.Settings.Default.Auto_Connect = autoConnectEnabled;
            Properties.Settings.Default.Save();
        }

        private void Debug_Log_Changed(object sender, RoutedEventArgs e)
        {
            bool on = Debug_Log_CheckBox.IsChecked == true;
            Properties.Settings.Default.Debug_Logging = on;
            Properties.Settings.Default.Save();

            AppLog.Level = on ? LogLevel.Debug : LogLevel.Info;
            if (on) AppLog.EnableFile();
            AppLog.Info("Debug logging " + (on ? "ON" : "OFF") +
                        (AppLog.FileEnabled ? " (file: " + AppLog.FilePath + ")" : ""));
        }

        private async void Start_CPU_data_Click(object sender, RoutedEventArgs e)
        {
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                bool monitoring = lastRemoteSnapshot?.cpu?.monitoring == true;
                ShowRemoteActionResult(await remoteClient.SetCpuMonitoringAsync(!monitoring),
                                       monitoring ? "Remote CPU monitoring stopped" : "Remote CPU monitoring started");
                return;
            }

            if (Start_CPU_data.Content.ToString() == "Start")
            {
                try
                {
                    Start_CPU_data.Content = "Stop";

                    //LibreHardwareMonitor is opened at startup; just begin polling its CPU sensors.
                    CpuDataTimer.Start();
                }
                catch (Exception ex)
                {
                    CpuDataTimer.Stop();
                    Start_CPU_data.Content = "Start";
                    Debug.WriteLine("pCUE: could not start CPU monitoring: " + ex.Message);
                }
            }
            else if (Start_CPU_data.Content.ToString() == "Stop")
            {
                Start_CPU_data.Content = "Start";
                CpuDataTimer.Stop();
            }
        }
        #endregion
    }
}
