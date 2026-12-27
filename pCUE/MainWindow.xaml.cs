using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LibreHardwareMonitor.Hardware;
using System.Diagnostics;
using Microsoft.Win32;
using System.Threading;
using System.Threading.Tasks;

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
    /// Interaction logic for MainWindow.xaml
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

        //CPU monitoring via LibreHardwareMonitor (replaces Core Temp). Opened once at startup;
        //the CPU-data timer polls its sensors for temperature, clock and load.
        Computer thisComputer;
        readonly UpdateVisitor lhmUpdateVisitor = new UpdateVisitor();

        //Timer for CPU Data (instance fields: a second MainWindow must not double-subscribe).
        readonly System.Windows.Forms.Timer CpuDataTimer = new System.Windows.Forms.Timer();

        //Periodic UI refresh: keeps the tachometer panel honest about stale/lost signal. The
        //Min/Max/Avg statistics no longer need a timer - they are computed where each value is
        //produced (the poll loop and the CPU timer) instead of being parsed back out of TextBoxes.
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
        readonly object cpuLatestLock = new object();
        double latestCpuTemperature;
        double latestCpuClock;
        double latestCpuLoad;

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

        //Optional HTTP remote-control server. Off unless enabled on the command line.
        RemoteControlServer remoteServer;
        DiscoveryBeacon discoveryBeacon;

        //The same window can target local hardware or another pCUE instance. The client is pure
        //C# inside pCUE; the PowerShell CLI remains an optional operator tool, never a dependency.
        readonly PcueRemoteClient remoteClient;
        PcueStatusSnapshot lastRemoteSnapshot;
        readonly bool[] remoteSetpointDirty = new bool[6];
        bool remoteSnapshotApplying;
        string localWindowTitle = "pCUE - Cybenetics LTD";
        readonly int[] savedLocalModes = new int[6];
        readonly uint[] savedLocalSetpoints = new uint[6];
        bool savedLocalSync;
        bool savedLocalAverage;
        bool savedLocalAutoStart;
        bool savedLocalAutoConnect;
        bool savedLocalTachoAdjust;
        bool savedLocalCommanderConnected;
        bool savedLocalCpuMonitoring;
        bool savedLocalTachConnected;
        bool savedLocalRemoteEnabled;
        string savedLocalCommanderFirmware;
        string savedLocalHoldDisplay;
        int savedLocalTachAssignment;
        bool localUiStateSaved;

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

            //Periodic tachometer-panel refresh
            Set_Min_Max_AVG_timer.Tick += new EventHandler(Set_Min_Max_AVG_timer_Tick);
            Set_Min_Max_AVG_timer.Interval = 500; // specify interval time as you want
            Set_Min_Max_AVG_timer.Start();

            // CPU sensors via LibreHardwareMonitor (CPU only - that is all pCUE displays).
            // Requires admin rights, which the app manifest already requests.
            thisComputer = new Computer() { IsCpuEnabled = true };
            try { thisComputer.Open(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: LibreHardwareMonitor open failed: " + ex.Message); }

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
            automaticUpdateTimer.Tick += async (sender, args) =>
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
            try { thisComputer?.Close(); }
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
            //only keeps the bench-tachometer readout honest about stale/lost signal.
            if (!IsRemoteMode) Update_Tach_Panel();
        }

        //Shows the running average of each fan in its own column (ed28..ed33)
        private void Set_Fan_Average_Column()
        {
            TextBox[] avg = { ed28, ed29, ed30, ed31, ed32, ed33 };
            for (int ch = 0; ch < 6; ch++)
                avg[ch].Text = Math.Round(stats.Average(StatFanBase + ch)).ToString();
        }

        //Generic Functions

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
            try { coolingControllersWindow = new CoolingControllersWindow(thisComputer) { Owner = this }; coolingControllersWindow.ShowDialog(); }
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
        //Walks the LibreHardwareMonitor tree and refreshes every hardware/sensor reading in one pass.
        private class UpdateVisitor : IVisitor
        {
            public void VisitComputer(IComputer computer) { computer.Traverse(this); }
            public void VisitHardware(IHardware hardware)
            {
                hardware.Update();
                foreach (IHardware sub in hardware.SubHardware) sub.Accept(this);
            }
            public void VisitSensor(ISensor sensor) { }
            public void VisitParameter(IParameter parameter) { }
        }

        private bool cpuPollRunning;

        private void CpuDataTimer_Tick(object sender, EventArgs e)
        {
            if (thisComputer == null) return;
            // LHM hardware.Update() can block for tens of ms on its kernel driver; running it on
            // the UI thread is jank by construction and stacks with the 500 ms tach timer.
            // Poll on the pool and marshal only the three formatted values back.
            if (cpuPollRunning) return;
            cpuPollRunning = true;

            Task.Run(() =>
            {
                try
                {
                    //Refresh all CPU sensor values for this pass.
                    thisComputer.Accept(lhmUpdateVisitor);

                double tempSum = 0; int tempCount = 0;   // per-core temps, used only if no package/average sensor exists
                double clockSum = 0; int clockCount = 0; // per-core clocks, averaged into a single figure
                double? coreAvgClk = null;               // "Cores (Average)" package-level clock, if exposed (preferred)
                double? coreAvgTemp = null;              // "Core Average", if the CPU exposes it
                double? packageTemp = null;              // "CPU Package" / "Core (Tctl/Tdie)"
                double? totalLoad = null;                // "CPU Total"

                foreach (IHardware hw in thisComputer.Hardware)
                {
                    if (hw.HardwareType != HardwareType.Cpu) continue;

                    foreach (ISensor s in hw.Sensors)
                    {
                        if (!s.Value.HasValue) continue;
                        double v = s.Value.Value;

                        switch (s.SensorType)
                        {
                            case SensorType.Temperature:
                                if (s.Name == "Core Average") coreAvgTemp = v;
                                else if (s.Name == "CPU Package" || s.Name == "Core (Tctl/Tdie)") packageTemp = v;
                                else if (s.Name.StartsWith("CPU Core #") || s.Name.StartsWith("Core #"))
                                { tempSum += v; tempCount++; }
                                break;

                            case SensorType.Clock:
                                // Prefer the chip's package-level "Cores (Average)"; otherwise average
                                // the real per-core clocks. "Core #N (Effective)" also starts with
                                // "Core #"; excluding it keeps the average to the nominal per-core
                                // clocks (effective variants read low at partial load and would drag
                                // the reported speed down).
                                if (s.Name == "Cores (Average)")
                                    coreAvgClk = v;
                                else if ((s.Name.StartsWith("CPU Core #") || s.Name.StartsWith("Core #"))
                                    && !s.Name.Contains("Effective"))
                                { clockSum += v; clockCount++; }
                                break;

                            case SensorType.Load:
                                if (s.Name == "CPU Total") totalLoad = v;
                                break;
                        }
                    }
                }

                //Prefer the chip's own average/package temperature; otherwise average the per-core readings.
                double temperature = coreAvgTemp ?? packageTemp ?? (tempCount > 0 ? tempSum / tempCount : 0.0);
                double clock = coreAvgClk ?? (clockCount > 0 ? clockSum / clockCount : 0.0);
                double load = totalLoad ?? 0.0;

                lock (cpuLatestLock)
                {
                    latestCpuTemperature = temperature;
                    latestCpuClock = clock;
                    latestCpuLoad = load;
                }

                //Feed the statistics where the values are produced, then render Min/Max (or AVG).
                stats.Add(StatCpuTemp, temperature);
                stats.Add(StatCpuClock, clock);
                stats.Add(StatCpuLoad, load);

                string tempText = temperature.ToString("0.0");
                string clockText = clock.ToString("N1");
                string loadText = load.ToString("N1");
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    try
                    {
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
                Debug.WriteLine("pCUE: CPU sensor read failed: " + ex.Message);
            }
            finally { cpuPollRunning = false; }
            });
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
        //Statistics are computed where each value is produced - the fan poll loop and the CPU
        //timer call stats.Add(...) and then render - instead of the old scheme of parsing the
        //Current column's TextBox text back into numbers every 500 ms. Semantics preserved from
        //the original Set_min_max: only readings > 0 count; Min never regresses to 0; the shared
        //rollover counter resets everything after ~27.8 hours at 500 ms sampling.

        /// <summary>One series' running min/max/average over its non-zero samples.</summary>
        private sealed class RunStat
        {
            private double _sum;
            private long _count;
            private double? _min;
            private double? _max;

            public double? Min { get { return _min; } }
            public double? Max { get { return _max; } }
            public double Average { get { return _count > 0 ? _sum / _count : 0.0; } }

            public void Add(double value)
            {
                if (value <= 0 || double.IsNaN(value) || double.IsInfinity(value)) return;
                _sum += value;
                _count++;
                if (_min == null || value < _min.Value) _min = value;
                if (_max == null || value > _max.Value) _max = value;
            }

            public void Reset()
            {
                _sum = 0; _count = 0; _min = null; _max = null;
            }
        }

        /// <summary>
        /// All series plus the shared rollover counter of the original implementation: after
        /// 100,000 counted samples (about 27.8 h at the 500 ms cadence) every figure resets.
        /// </summary>
        private sealed class RunStatSet
        {
            private const int RolloverSamples = 100000;
            private readonly object _gate = new object();
            private readonly RunStat[] _items;
            private int _counted;

            public RunStatSet(int seriesCount)
            {
                _items = new RunStat[seriesCount];
                for (int i = 0; i < seriesCount; i++) _items[i] = new RunStat();
            }

            public void Add(int series, double value)
            {
                if (series < 0 || series >= _items.Length) return;
                lock (_gate)
                {
                    if (_counted >= RolloverSamples) ResetNoLock();
                    if (value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)) _counted++;
                    _items[series].Add(value);
                }
            }

            public double Min(int series)
            {
                lock (_gate)
                    return InRange(series) && _items[series].Min.HasValue ? _items[series].Min.Value : 0.0;
            }

            public double Max(int series)
            {
                lock (_gate)
                    return InRange(series) && _items[series].Max.HasValue ? _items[series].Max.Value : 0.0;
            }

            public double Average(int series)
            {
                lock (_gate)
                    return InRange(series) ? _items[series].Average : 0.0;
            }

            private bool InRange(int series) { return series >= 0 && series < _items.Length; }

            public void Reset()
            {
                lock (_gate) ResetNoLock();
            }

            private void ResetNoLock()
            {
                _counted = 0;
                foreach (RunStat s in _items) s.Reset();
            }
        }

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

            int fan_speed = 0;

           fan_speed = (int)Fan_Numeric_Boxes[fan].Value;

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

        #region Remote control API (IRemoteControlTarget)
        //Every member here can be called from an HTTP worker thread, so anything that touches WPF
        //or shared UI state is marshalled onto the UI thread with InvokeOnUi (Dispatcher.Invoke
        //with a timeout). The timeout matters: if the UI thread is ever blocked - a modal
        //MessageBox, a synchronous HID connect - an unbounded Invoke would queue every 500 ms
        //remote poll behind it forever. HID calls themselves are serialized inside
        //CommanderProDevice and are safe from any thread.

        private static readonly TimeSpan UiInvokeTimeout = TimeSpan.FromSeconds(10);

        private T InvokeOnUi<T>(Func<T> fn)
        {
            if (Dispatcher.CheckAccess()) return fn();
            return Dispatcher.Invoke(fn, System.Windows.Threading.DispatcherPriority.Normal,
                CancellationToken.None, UiInvokeTimeout);
        }

        private void InvokeOnUi(Action action)
        {
            if (Dispatcher.CheckAccess()) { action(); return; }
            Dispatcher.Invoke(action, System.Windows.Threading.DispatcherPriority.Normal,
                CancellationToken.None, UiInvokeTimeout);
        }

        //Fan numbers are 1-6 on the wire (matching the UI labels); channels are 0-5 internally.
        private static bool TryChannel(int fan, out int channel, out string error)
        {
            channel = fan - 1;
            if (fan < 1 || fan > 6)
            {
                error = "fan must be 1-6 (got " + fan + ").";
                return false;
            }
            error = null;
            return true;
        }

        public PcueStatusSnapshot GetStatus()
        {
            // HID/tach reads stay off the UI thread; only WPF controls are fetched inside InvokeOnUi.
            // One meter reference for the whole snapshot, so a concurrent source change cannot pair
            // one meter's reading with the other's identity.
            IBenchTachometer tach = bench_tach;
            bool tachConnected = tach != null && tach.IsConnected;
            double? tachRpm = tachConnected ? tach.ReadRpm() : null;
            bool tachReconnecting = tach != null && tach.IsReconnecting;
            bool tachBattery = tach != null && tach.BatteryLow;
            string tachSource = SourceOf(tach);
            string tachDetail = tach?.Detail;
            int tachAssigned = tachAssignedChannel;
            int? holdDuty;
            string dutySource;
            bool holdRunning = rpmHold != null && rpmHold.IsRunning;
            if (holdRunning)
            {
                holdDuty = rpmHold.CurrentDuty;
                dutySource = "loop";
            }
            else
            {
                int tracked = commander.LastCommandedDuty(holdChannel);
                holdDuty = tracked >= 0 ? (int?)tracked : null;
                dutySource = tracked >= 0 ? "tracked" : "unknown";
            }

            return InvokeOnUi(new Func<PcueStatusSnapshot>(delegate
            {
                var fans = new List<PcueFanStatus>();
                for (int ch = 0; ch < 6; ch++)
                {
                    int rpm;
                    lock (fanRpmLock) rpm = latestFanRpm[ch];

                    string mode = "unknown";
                    if (ch < Fan_Mode_Controls.Length)
                    {
                        switch (Fan_Mode_Controls[ch].SelectedIndex)
                        {
                            case 0: mode = "auto"; break;
                            case 1: mode = "3pin"; break;
                            case 2: mode = "4pin"; break;
                            case 3: mode = "disconnect"; break;
                        }
                    }

                    fans.Add(new PcueFanStatus
                    {
                        fan = ch + 1,
                        rpm = rpm,
                        mode = mode,
                        setpoint = ch < Fan_Numeric_Boxes.Length ? (int)Fan_Numeric_Boxes[ch].Value : 0,
                        min = stats.Min(StatFanBase + ch),
                        max = stats.Max(StatFanBase + ch),
                        average = stats.Average(StatFanBase + ch),
                    });
                }

                double? tachRpmSnapshot = tachRpm;

                //The duty reported here must be honest about its source. The old behaviour - always
                //reporting the hold controller's last value even after it stopped - once showed 32%
                //while the fan really ran at ~50%, and cost bench time. While a hold runs the
                //controller's value IS live; otherwise report what pCUE last commanded on that
                //channel, or nothing at all when this session never has.
                //(tachRpm/holdDuty captured above, off the UI thread.)
                int? holdDutySnapshot = holdDuty;
                string dutySourceSnapshot = dutySource;

                double cpuTempSnapshot, cpuClockSnapshot, cpuLoadSnapshot;
                lock (cpuLatestLock)
                {
                    cpuTempSnapshot = latestCpuTemperature;
                    cpuClockSnapshot = latestCpuClock;
                    cpuLoadSnapshot = latestCpuLoad;
                }

                return new PcueStatusSnapshot
                {
                    app = "pCUE",
                    protocolVersion = PcueRemoteClient.MinimumProtocolVersion,
                    version = AppUpdateService.InstalledVersion,
                    machine = Environment.MachineName,
                    updatedUtc = DateTime.UtcNow.ToString("o"),
                    commander = new PcueCommanderStatus
                    {
                        connected = Corsair_Commander_Connected,
                        firmware = Commander_SN.Text,
                    },
                    cpu = new PcueCpuStatus
                    {
                        temperature = CPU_array.Length > 0 ? CPU_array[0].Text : null,
                        mhz = CPU_array.Length > 3 ? CPU_array[3].Text : null,
                        load = CPU_array.Length > 6 ? CPU_array[6].Text : null,
                        monitoring = CpuDataTimer.Enabled,
                        temperatureStats = new PcueMetricStatus
                        {
                            current = cpuTempSnapshot,
                            min = stats.Min(StatCpuTemp),
                            max = stats.Max(StatCpuTemp),
                            average = stats.Average(StatCpuTemp),
                        },
                        mhzStats = new PcueMetricStatus
                        {
                            current = cpuClockSnapshot,
                            min = stats.Min(StatCpuClock),
                            max = stats.Max(StatCpuClock),
                            average = stats.Average(StatCpuClock),
                        },
                        loadStats = new PcueMetricStatus
                        {
                            current = cpuLoadSnapshot,
                            min = stats.Min(StatCpuLoad),
                            max = stats.Max(StatCpuLoad),
                            average = stats.Average(StatCpuLoad),
                        },
                    },
                    fans = fans,
                    tachometer = new PcueTachometerStatus
                    {
                        connected = tachConnected,
                        reconnecting = tachReconnecting,
                        rpm = tachRpmSnapshot,              // null = stale or no signal
                        batteryLow = tachBattery,
                        assignedFan = tachAssigned >= 0 ? (int?)(tachAssigned + 1) : null,
                        source = tachSource,
                        detail = tachDetail,
                    },
                    hold = new PcueHoldStatus
                    {
                        running = holdRunning,
                        status = rpmHold != null ? rpmHold.Status.ToString() : FanHoldStatus.Idle.ToString(),
                        display = Hold_Status_Label.Text,
                        fan = holdChannel >= 0 ? (int?)(holdChannel + 1) : null,
                        duty = holdDutySnapshot,            // null when this session never set one
                        dutySource = dutySourceSnapshot,
                        target = (int)holdConfig.TargetRpm,
                        tachoAdjust = Tacho_Adjust_CheckBox.IsChecked == true,
                    },
                    settings = new PcueUiSettingsStatus
                    {
                        averageValues = AVG_values.IsChecked == true,
                        autoStart = autostartCheckBox.IsChecked == true,
                        autoConnect = Auto_Connect_CheckBox.IsChecked == true,
                    },
                };
            }));
        }

        public PwmAcquisitionStatus GetAcquisitionStatus() { return acquisition.Status; }
        public Task<PwmAcquisitionStatus> ReadAcquisitionStatusAsync(int channel) { return acquisition.ReadStatusAsync(channel); }

        public async Task<PwmAcquisitionResponse> ExecuteAcquisitionAsync(string action, PwmAcquisitionRequest request)
        {
            string refusal = InvokeOnUi(new Func<string>(() =>
            {
                if (IsRemoteMode) return "Acquisition must target this PC, not a remote proxy.";
                if (action == "lease" && rpmHold != null && rpmHold.IsRunning)
                    return "Stop the ordinary RPM hold before acquiring the acoustic fixture.";
                return null;
            }));
            if (refusal != null) return new PwmAcquisitionResponse { ok = false, error = refusal, status = acquisition.Status };
            return await acquisition.ExecuteAsync(action, request).ConfigureAwait(false);
        }

        public string SetFanDuty(int fan, int duty)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (!TryChannel(fan, out int channel, out string error)) return error;
            if (duty < 0 || duty > 100) return "value must be 0-100 (percent).";
            if (!Corsair_Commander_Connected) return "Commander PRO is not connected.";

            //A remote duty command is the caller taking over from the hold loop.
            InvokeOnUi(new Action(delegate { StopRpmHold("remote duty command"); }));
            if (!Commander_Pro_Set_Fan_Power(channel, duty))
                return "device rejected WRITE_FAN_POWER for fan " + fan + ".";
            return null;
        }

        public string SetFanRpm(int fan, int rpm)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (!TryChannel(fan, out int channel, out string error)) return error;
            if (rpm <= 100 || rpm > 3500) return "value must be 101-3500 RPM (<=100 would be read as a percent).";
            if (!Corsair_Commander_Connected) return "Commander PRO is not connected.";

            InvokeOnUi(new Action(delegate { StopRpmHold("remote rpm command"); }));
            if (!Commander_Pro_Set_Fan_Speed(channel, rpm))
                return "device rejected WRITE_FAN_SPEED for fan " + fan +
                       " - fixed RPM needs a 4-pin/PWM channel.";
            return null;
        }

        public string SetFanMode(int fan, string mode)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (!TryChannel(fan, out int channel, out string error)) return error;
            if (!Corsair_Commander_Connected) return "Commander PRO is not connected.";

            int index;
            switch ((mode ?? "").Trim().ToLowerInvariant())
            {
                case "auto": index = 0; break;
                case "3pin": case "3-pin": case "dc": index = 1; break;
                case "4pin": case "4-pin": case "pwm": index = 2; break;
                case "disconnect": case "off": index = 3; break;
                default: return "value must be auto | 3pin | 4pin | disconnect.";
            }

            //Setting SelectedIndex raises SelectionChanged when the index changes; if the UI is
            //already on that index, apply the write explicitly so idempotent calls never read a
            //stale fanModeWriteOk flag.
            InvokeOnUi(delegate
            {
                if (Fan_Mode_Controls[channel].SelectedIndex != index)
                    Fan_Mode_Controls[channel].SelectedIndex = index;
                else
                    ApplyLocalFanModeSelection(channel);
            });
            if (!Volatile.Read(ref fanModeWriteOk[channel]))
                return "device rejected the mode change for fan " + fan + ".";
            return null;
        }

        public string ApplyFanSetpoints(int[] values)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (values == null || values.Length != 6) return "values must contain exactly six setpoints.";
            for (int i = 0; i < values.Length; i++)
                if (values[i] < 0 || values[i] > 3500)
                    return "fan " + (i + 1) + " setpoint must be 0-3500.";
            if (!Corsair_Commander_Connected) return "Commander PRO is not connected.";

            string result = null;
            InvokeOnUi(new Action(delegate
            {
                //Populate the six boxes without the local Sync checkbox rewriting each assignment
                //from Fan #1. Restore Sync immediately; it remains a view/edit convenience.
                bool sync = Sync_Fans_CheckBox.IsChecked == true;
                suppressSyncAlignment = true;
                Sync_Fans_CheckBox.IsChecked = false;
                try
                {
                    for (int i = 0; i < 6; i++) Fan_Numeric_Boxes[i].Value = (uint)values[i];
                }
                finally
                {
                    Sync_Fans_CheckBox.IsChecked = sync;
                    suppressSyncAlignment = false;
                }

                StopRpmHold("remote batch setpoints");
                var rejected = new List<string>();
                for (int i = 0; i < 6; i++)
                    if (!Set_Fan_Speed_Function_Commander_Pro(i)) rejected.Add("fan " + (i + 1));
                if (rejected.Count > 0)
                    result = "device rejected " + string.Join(", ", rejected) +
                             " (fixed RPM needs a 4-pin/PWM channel).";
            }));
            return result;
        }

        public string StartHold(int fan, int rpm)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (!TryChannel(fan, out int channel, out string error)) return error;
            if (rpm <= 0 || rpm > 3500) return "rpm must be 1-3500.";

            string result = null;
            InvokeOnUi(new Action(delegate
            {
                if (rpmHold != null && rpmHold.IsRunning) { result = "A hold is already running; stop it first."; return; }
                //Before anything below changes the assignment, the checkbox or the setpoint.
                if (tachSourceSwitching) { result = TachSwitchPending; return; }
                Tach_Fan_Assign.SelectedIndex = fan;          // index 0 is "None"
                Tacho_Adjust_CheckBox.IsChecked = true;       // keep the UI honest about what is driving
                Fan_Numeric_Boxes[fan - 1].Value = (uint)rpm; // the fan's own box is the setpoint now
                StartRpmHold(fan - 1, rpm);
                //StartRpmHold reports its own reason (no feedback, not connected, ...).
                if (rpmHold == null || !rpmHold.IsRunning) result = Hold_Status_Label.Text;
            }));
            return result;
        }

        public string StopHold()
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            InvokeOnUi(new Action(delegate { StopRpmHold("remote stop"); }));
            return null;
        }

        public object GetHoldConfig()
        {
            return new
            {
                holdConfig.TargetRpm,
                holdConfig.RpmTolerance,
                holdConfig.MinDuty,
                holdConfig.MaxDuty,
                holdConfig.StartDuty,
                holdConfig.CoarseDutyStep,
                holdConfig.FineDutyStep,
                holdConfig.CoarseErrorThreshold,
                holdConfig.SampleIntervalMs,
                holdConfig.SettleDelayMs,
                holdConfig.StabilizationTimeMs,
                holdConfig.TimeoutMs,
                holdConfig.RpmFilterWindow,
                holdConfig.MaxInvalidRpmSamples,
                holdConfig.DitherEnabled,
            };
        }

        /// <summary>
        /// Live-tune the hold loop. Only the supplied keys change. Takes effect on the next Start;
        /// the target can also be retargeted live while running.
        /// </summary>
        public string SetHoldConfig(Func<string, double?> get)
        {
            return InvokeOnUi(new Func<string>(delegate
            {
                try
                {
                    //Apply atomically only after validating the whole request. A running loop
                    //owns a separate copy; only UpdateTarget is intentionally live.
                    var next = holdConfig.CopyValidated();
                    double Number(string key, double current)
                    {
                        double value = get(key) ?? current;
                        if (double.IsNaN(value) || double.IsInfinity(value))
                            throw new ArgumentException(key + " must be finite.");
                        return value;
                    }
                    int Whole(string key, int current)
                    {
                        double value = Number(key, current);
                        if (value != Math.Truncate(value) || value < int.MinValue || value > int.MaxValue)
                            throw new ArgumentException(key + " must be a whole number in range.");
                        return (int)value;
                    }
                    next.RpmTolerance = Number("tolerance", next.RpmTolerance);
                    next.MinDuty = Whole("minDuty", next.MinDuty);
                    next.MaxDuty = Whole("maxDuty", next.MaxDuty);
                    next.StartDuty = Whole("startDuty", next.StartDuty);
                    next.CoarseDutyStep = Whole("coarseStep", next.CoarseDutyStep);
                    next.FineDutyStep = Whole("fineStep", next.FineDutyStep);
                    next.CoarseErrorThreshold = Number("coarseThreshold", next.CoarseErrorThreshold);
                    next.SampleIntervalMs = Whole("sampleInterval", next.SampleIntervalMs);
                    next.SettleDelayMs = Whole("settleDelay", next.SettleDelayMs);
                    next.StabilizationTimeMs = Whole("stabilizeTime", next.StabilizationTimeMs);
                    next.TimeoutMs = Whole("timeout", next.TimeoutMs);
                    next.RpmFilterWindow = Whole("filterWindow", next.RpmFilterWindow);
                    next.MaxInvalidRpmSamples = Whole("maxInvalid", next.MaxInvalidRpmSamples);
                    next.DitherEnabled = Number("dither", next.DitherEnabled ? 1 : 0) != 0;
                    next.TargetRpm = Number("target", next.TargetRpm);
                    if (next.TargetRpm > 3500) return "target must be 1-3500 RPM.";
                    next = next.CopyValidated();
                    holdConfig = next;
                    if (get("target").HasValue)
                    {
                        if (holdChannel >= 0 && holdChannel < Fan_Numeric_Boxes.Length)
                            Fan_Numeric_Boxes[holdChannel].Value = (uint)next.TargetRpm;
                        if (rpmHold != null && rpmHold.IsRunning)
                        {
                            try { rpmHold.UpdateTarget(next.TargetRpm); }
                            catch (ArgumentException ex) { return ex.Message; }
                        }
                    }
                    AppLog.Info("Hold config updated via remote API (target live; other settings on next start).");
                    return null;
                }
                catch (ArgumentException ex) { return ex.Message; }
                catch (TimeoutException) { return "UI busy; try again."; }
            }));
        }

        /// <summary>
        /// Renders a window to a PNG. Uses RenderTargetBitmap over the live visual tree rather than
        /// a desktop grab, so it works regardless of what is on top, whether the window is minimised,
        /// or whether anyone is logged in at the console. It captures the client area only - window
        /// chrome is drawn by Windows, not by WPF.
        /// </summary>
        public byte[] CaptureScreenshot(string window)
        {
            return InvokeOnUi(new Func<byte[]>(delegate
            {
                try
                {
                    Window target = this;
                    if (!string.IsNullOrEmpty(window) &&
                        window.Trim().Equals("help", StringComparison.OrdinalIgnoreCase))
                    {
                        //Measure/Arrange alone is NOT enough: a window that has never been shown has
                        //no built visual tree, and RenderTargetBitmap then produces a blank image.
                        //Show it far off-screen so WPF applies templates and lays it out for real.
                        var help = new HelpWindow
                        {
                            WindowStartupLocation = WindowStartupLocation.Manual,
                            Left = -32000,
                            Top = -32000,
                            ShowInTaskbar = false,
                        };
                        try
                        {
                            help.Show();
                            help.UpdateLayout();
                            return RenderToPng(help, (int)Math.Ceiling(help.ActualWidth),
                                                     (int)Math.Ceiling(help.ActualHeight));
                        }
                        finally { try { help.Close(); } catch { } }
                    }

                    int w = (int)Math.Ceiling(target.ActualWidth);
                    int h = (int)Math.Ceiling(target.ActualHeight);
                    if (w <= 0 || h <= 0) { w = (int)target.Width; h = (int)target.Height; }
                    return RenderToPng(target, w, h);
                }
                catch (Exception ex)
                {
                    AppLog.Error("Screenshot failed: " + ex.Message);
                    return null;
                }
            }));
        }

        private static byte[] RenderToPng(System.Windows.Media.Visual visual, int width, int height)
        {
            if (width <= 0 || height <= 0) return null;
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
            using var ms = new System.IO.MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }

        public string SetCommanderOpen(bool open)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            string result = null;
            try
            {
                InvokeOnUi(new Action(delegate
                {
                    bool isOpen = Open_Corsair_Commander.Content.ToString() == "Close";
                    if (open == isOpen) { result = null; return; }      // already in the wanted state
                    if (open)
                    {
                        if (!TryOpenCommander(false, out string err))
                            result = string.IsNullOrWhiteSpace(err) ? "Could not open the Commander PRO." : err;
                    }
                    else
                    {
                        DisconnectCommanderPro("● Disconnected", System.Windows.Media.Brushes.Gainsboro);
                    }
                }));
            }
            catch (TimeoutException) { return "UI busy; try again."; }
            return result;
        }

        public string SetCpuMonitoring(bool on)
        {
            try
            {
                InvokeOnUi(new Action(delegate
                {
                    bool running = Start_CPU_data.Content.ToString() == "Stop";
                    if (on != running) Start_CPU_data_Click(this, null);
                }));
            }
            catch (TimeoutException) { return "UI busy; try again."; }
            return null;
        }

        public string SetTachConnected(bool connected)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            string result = null;
            try
            {
                InvokeOnUi(new Action(delegate
                {
                    if (tachSourceSwitching) { result = TachSwitchPending; return; }
                    IBenchTachometer tach = bench_tach;
                    try
                    {
                        //Disconnect always runs: it also ends a wait for a dropped meter to come back.
                        if (!connected) tach.Disconnect();
                        else if (!tach.IsConnected) tach.Connect();
                    }
                    catch (Exception ex) { result = ex.Message; }
                }));
            }
            catch (TimeoutException) { return "UI busy; try again."; }
            return result;
        }

        public string SetTachAssignment(int fan)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            if (fan < 0 || fan > 6) return "fan must be 0 (none) or 1-6.";
            InvokeOnUi(new Action(delegate { Tach_Fan_Assign.SelectedIndex = fan; }));
            return null;
        }

        public string SetTachSource(string source)
        {
            if (TachSourceIndex(source) < 0) return "source must be " + PcueTachSources.Hid + " or " + PcueTachSources.Optical + ".";
            Task<string> switching = null;
            try { InvokeOnUi(new Action(delegate { switching = SwitchTachSourceAsync(source); })); }
            catch (TimeoutException) { return "UI busy; try again."; }
            //Waited for here, on the HTTP worker thread: the switch finishes on the UI thread, and the
            //caller is told what actually happened rather than that a request was queued. The wait
            //ends before the embedded client's own 7 s timeout, so the caller always gets an answer.
            return switching.Wait(5000) ? switching.Result
                : "The tachometer change is still in progress; read /status for the source it ends on.";
        }

        public string ResetStats()
        {
            InvokeOnUi(new Action(delegate { Reset_function(); }));
            return null;
        }

        public string SetAverageValues(bool on)
        {
            InvokeOnUi(new Action(delegate { AVG_values.IsChecked = on; }));
            return null;
        }

        public string SetAutoStart(bool on)
        {
            InvokeOnUi(new Action(delegate { autostartCheckBox.IsChecked = on; }));
            return null;
        }

        public string SetAutoConnect(bool on)
        {
            InvokeOnUi(new Action(delegate { Auto_Connect_CheckBox.IsChecked = on; }));
            return null;
        }

        public string SetTachoAdjust(bool on)
        {
            if (AcquisitionLeased) return AcquisitionBusy;
            InvokeOnUi(new Action(delegate { Tacho_Adjust_CheckBox.IsChecked = on; }));
            return null;
        }

        public string KillIcue()
        {
            InvokeOnUi(new Action(delegate { Kill_iCUE_Function(); }));
            return null;
        }

        #region In-app remote pCUE client
        private void Target_Mode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Remote_Client_Host_Box == null || remoteClient == null) return; //XAML still loading
            if (AcquisitionLeased && Target_Mode_Combo.SelectedIndex != 0)
            {
                Target_Mode_Combo.SelectedIndex = 0;
                SetStatus(AcquisitionBusy, UpdateAlertBrush);
                return;
            }
            ApplyTargetModeUi();
        }

        private void SaveLocalUiState()
        {
            for (int i = 0; i < 6; i++)
            {
                savedLocalModes[i] = Fan_Mode_Controls[i].SelectedIndex;
                savedLocalSetpoints[i] = Fan_Numeric_Boxes[i].Value;
            }
            savedLocalSync = Sync_Fans_CheckBox.IsChecked == true;
            savedLocalAverage = AVG_values.IsChecked == true;
            savedLocalAutoStart = autostartCheckBox.IsChecked == true;
            savedLocalAutoConnect = Auto_Connect_CheckBox.IsChecked == true;
            savedLocalTachoAdjust = Tacho_Adjust_CheckBox.IsChecked == true;
            savedLocalCommanderConnected = Corsair_Commander_Connected;
            savedLocalCpuMonitoring = CpuDataTimer.Enabled;
            savedLocalTachConnected = bench_tach != null && bench_tach.IsConnected;
            savedLocalRemoteEnabled = Remote_Enable_CheckBox.IsChecked == true;
            savedLocalCommanderFirmware = Commander_SN.Text;
            savedLocalHoldDisplay = Hold_Status_Label.Text;
            savedLocalTachAssignment = Tach_Fan_Assign.SelectedIndex;
            localUiStateSaved = true;
        }

        private void RestoreLocalUiState()
        {
            remoteSnapshotApplying = true;
            try
            {
                if (localUiStateSaved)
                {
                    Sync_Fans_CheckBox.IsChecked = false;
                    for (int i = 0; i < 6; i++)
                    {
                        Fan_Mode_Controls[i].SelectedIndex = savedLocalModes[i];
                        Fan_Numeric_Boxes[i].Value = savedLocalSetpoints[i];
                    }
                    Sync_Fans_CheckBox.IsChecked = savedLocalSync;
                    AVG_values.IsChecked = savedLocalAverage;
                    autostartCheckBox.IsChecked = savedLocalAutoStart;
                    Auto_Connect_CheckBox.IsChecked = savedLocalAutoConnect;
                    autoConnectEnabled = savedLocalAutoConnect;
                    Tacho_Adjust_CheckBox.IsChecked = savedLocalTachoAdjust;
                    Tach_Fan_Assign.SelectedIndex = savedLocalTachAssignment;
                }

                for (int ch = 0; ch < 6; ch++)
                {
                    int current;
                    lock (fanRpmLock) current = latestFanRpm[ch];
                    Fan_array[ch * 3].Text = current.ToString();
                    Fan_array[ch * 3 + 1].Text = FormatStat(StatFanBase + ch, stats.Min(StatFanBase + ch));
                    Fan_array[ch * 3 + 2].Text = FormatStat(StatFanBase + ch, stats.Max(StatFanBase + ch));
                }
                Set_Fan_Average_Column();
                double cpuTempRestored, cpuClockRestored, cpuLoadRestored;
                lock (cpuLatestLock)
                {
                    cpuTempRestored = latestCpuTemperature;
                    cpuClockRestored = latestCpuClock;
                    cpuLoadRestored = latestCpuLoad;
                }
                CPU_array[0].Text = cpuTempRestored.ToString("0.0");
                CPU_array[3].Text = cpuClockRestored.ToString("N1");
                CPU_array[6].Text = cpuLoadRestored.ToString("N1");
                RenderCpuMinMaxColumns();
                Commander_SN.Text = savedLocalCommanderFirmware ?? "";
                Open_Corsair_Commander.Content = Corsair_Commander_Connected ? "Close" : "Open";
                SetStatus(Corsair_Commander_Connected ? "● Connected" : "● Disconnected",
                          Corsair_Commander_Connected ? System.Windows.Media.Brushes.Lime
                                                     : System.Windows.Media.Brushes.Gainsboro);
                IBenchTachometer localTach = bench_tach;
                ShowTachConnection(localTach.IsConnected, localTach.IsReconnecting);
                Tach_RPM_Readout.Text = "----";
                Tach_Battery_Label.Visibility = Visibility.Collapsed;
                ShowTachSource(LocalTachSource);
                ShowTachDetail(null);
                Hold_Status_Label.Text = savedLocalHoldDisplay ?? "";

                if (localUiStateSaved)
                {
                    if (savedLocalCpuMonitoring)
                    {
                        CpuDataTimer.Start();
                        Start_CPU_data.Content = "Stop";
                    }
                    if (savedLocalCommanderConnected && !Corsair_Commander_Connected)
                        Open_Corsair_Commander_Click(this, null);
                    if (savedLocalTachConnected && bench_tach != null && !bench_tach.IsConnected)
                    {
                        try { bench_tach.Connect(); }
                        catch (Exception ex) { AppLog.Warn("Could not restore the local tachometer: " + ex.Message); }
                    }
                }
            }
            finally { remoteSnapshotApplying = false; }
        }

        private void ApplyTargetModeUi()
        {
            bool remote = IsRemoteMode;
            Remote_Client_Host_Box.IsEnabled = remote;
            Remote_Client_Port_Box.IsEnabled = remote;
            Remote_Client_Token_Box.IsEnabled = remote;
            Remote_Client_Connect_Button.IsEnabled = remote;
            Remote_Client_Discover_Button.IsEnabled = remote;

            //A client-mode pCUE never proxies its selected target to a third instance. This keeps
            //the server contract unambiguously local and prevents accidental control chains.
            Remote_Enable_CheckBox.IsEnabled = !remote;
            Remote_Port_Box.IsEnabled = !remote;
            Remote_Token_Box.IsEnabled = !remote;

            if (remote)
            {
                SaveLocalUiState();
                if (Remote_Enable_CheckBox.IsChecked == true) Remote_Enable_CheckBox.IsChecked = false;
                ApplyRemoteControlState();
                CpuDataTimer.Stop();
                Start_CPU_data.Content = "Start";
                SetRemoteActionControlsEnabled(false);
                Remote_Client_Status_Label.Text = "● Enter a remote pCUE host and connect";
                Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
            }
            else
            {
                remoteClient.Disconnect();
                lastRemoteSnapshot = null;
                Array.Clear(remoteSetpointDirty, 0, remoteSetpointDirty.Length);
                this.Title = localWindowTitle;
                Remote_Client_Connect_Button.Content = "Connect";
                Remote_Client_Status_Label.Text = "● This PC";
                Remote_Client_Status_Label.Foreground = UpdateInfoBrush;
                SetRemoteActionControlsEnabled(true);
                RestoreLocalUiState();
                if (localUiStateSaved) Remote_Enable_CheckBox.IsChecked = savedLocalRemoteEnabled;
            }
        }

        private void SetRemoteActionControlsEnabled(bool enabled)
        {
            Set_Fan_Speed.IsEnabled = enabled;
            Open_Corsair_Commander.IsEnabled = enabled;
            Start_CPU_data.IsEnabled = enabled;
            Tach_Connect_Button.IsEnabled = enabled;
            Tach_Fan_Assign.IsEnabled = enabled;
            Tach_Source_Combo.IsEnabled = enabled;
            Reset_Button.IsEnabled = enabled;
            Kill_iCUE_services.IsEnabled = enabled;
            AVG_values.IsEnabled = enabled;
            autostartCheckBox.IsEnabled = enabled;
            Auto_Connect_CheckBox.IsEnabled = enabled;
            Tacho_Adjust_CheckBox.IsEnabled = enabled;
            foreach (ComboBox mode in Fan_Mode_Controls) mode.IsEnabled = enabled;
        }

        private async void Remote_Client_Connect_Click(object sender, RoutedEventArgs e)
        {
            if (!IsRemoteMode) return;
            if (remoteClient.IsConnected)
            {
                remoteClient.Disconnect();
                Remote_Client_Connect_Button.Content = "Connect";
                Remote_Client_Status_Label.Text = "● Disconnected";
                Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
                SetRemoteActionControlsEnabled(false);
                return;
            }

            if (!int.TryParse(Remote_Client_Port_Box.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                SetRemoteClientError("Port must be 1-65535.");
                return;
            }

            Remote_Client_Connect_Button.IsEnabled = false;
            Remote_Client_Status_Label.Text = "● Connecting...";
            Remote_Client_Status_Label.Foreground = UpdateInfoBrush;
            try
            {
                SaveRemoteClientSettings();
                await remoteClient.ConnectAsync(Remote_Client_Host_Box.Text,
                                                port, Remote_Client_Token_Box.Password);
                if (!IsRemoteMode) { remoteClient.Disconnect(); return; }
                Remote_Client_Connect_Button.Content = "Disconnect";
            }
            catch (Exception ex) { SetRemoteClientError(ex.Message); }
            finally { Remote_Client_Connect_Button.IsEnabled = IsRemoteMode; }
        }

        private async void Remote_Client_Discover_Click(object sender, RoutedEventArgs e)
        {
            if (!IsRemoteMode) return;
            Remote_Client_Discover_Button.IsEnabled = false;
            Remote_Client_Status_Label.Text = "● Looking for pCUE on the LAN...";
            Remote_Client_Status_Label.Foreground = UpdateInfoBrush;
            try
            {
                PcueDiscoveryResult found = await remoteClient.DiscoverAsync();
                if (!IsRemoteMode) return;
                if (found == null) { SetRemoteClientError("No pCUE instance answered discovery."); return; }
                var uri = new Uri(found.url);
                Remote_Client_Host_Box.Text = uri.Host;
                Remote_Client_Port_Box.Text = uri.Port.ToString();
                SaveRemoteClientSettings();
                Remote_Client_Status_Label.Text = "● Found " + found.host + " (pCUE " + found.version + ")";
                Remote_Client_Status_Label.Foreground = System.Windows.Media.Brushes.Lime;
            }
            catch (Exception ex) { SetRemoteClientError("Discovery failed: " + ex.Message); }
            finally { Remote_Client_Discover_Button.IsEnabled = IsRemoteMode; }
        }

        private void Remote_Client_Settings_Changed(object sender, RoutedEventArgs e)
        {
            if (Remote_Client_Host_Box == null) return;
            SaveRemoteClientSettings();
        }

        private void SaveRemoteClientSettings()
        {
            Properties.Settings.Default.Remote_Client_Host = Remote_Client_Host_Box.Text.Trim();
            if (int.TryParse(Remote_Client_Port_Box.Text.Trim(), out int port) && port > 0 && port < 65536)
                Properties.Settings.Default.Remote_Client_Port = port;
            Properties.Settings.Default.Save();
            //The client token is deliberately not persisted.
        }

        private void RemoteClient_SnapshotReceived(object sender, PcueStatusSnapshot snapshot)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (IsRemoteMode) ApplyRemoteSnapshot(snapshot);
                }));
            }
            catch (Exception ex) { AppLog.Warn("Remote snapshot dispatch failed: " + ex.Message); }
        }

        private void RemoteClient_ConnectionChanged(object sender, PcueRemoteConnectionEventArgs e)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!IsRemoteMode) return;
                    Remote_Client_Status_Label.Text = "● " + e.Message;
                    Remote_Client_Status_Label.Foreground = e.Connected
                        ? System.Windows.Media.Brushes.Lime : UpdateAlertBrush;
                    Remote_Client_Connect_Button.Content = e.Connected ? "Disconnect" : "Connect";
                    SetRemoteActionControlsEnabled(e.Connected);
                }));
            }
            catch (Exception ex) { AppLog.Warn("Remote connection dispatch failed: " + ex.Message); }
        }

        private void ApplyRemoteSnapshot(PcueStatusSnapshot snapshot)
        {
            if (snapshot == null || snapshot.commander == null || snapshot.cpu == null ||
                snapshot.tachometer == null || snapshot.hold == null || snapshot.settings == null) return;

            lastRemoteSnapshot = snapshot;
            remoteSnapshotApplying = true;
            try
            {
                this.Title = localWindowTitle + " — Remote: " + (snapshot.machine ?? remoteClient.Endpoint);
                Remote_Client_Status_Label.Text = "● Connected to " + (snapshot.machine ?? remoteClient.Endpoint) +
                                                  " — pCUE " + snapshot.version;
                Remote_Client_Status_Label.Foreground = System.Windows.Media.Brushes.Lime;
                SetRemoteActionControlsEnabled(true);

                Commander_SN.Text = snapshot.commander.firmware ?? "";
                Open_Corsair_Commander.Content = snapshot.commander.connected ? "Close" : "Open";
                SetStatus(snapshot.commander.connected ? "● Connected" : "● Disconnected",
                          snapshot.commander.connected ? System.Windows.Media.Brushes.Lime
                                                       : System.Windows.Media.Brushes.Gainsboro);

                AVG_values.IsChecked = snapshot.settings.averageValues;
                CPU_box.Header = snapshot.settings.averageValues ? "CPU Current/AVG/Max" : "CPU Current/Min/Max";
                autostartCheckBox.IsChecked = snapshot.settings.autoStart;
                Auto_Connect_CheckBox.IsChecked = snapshot.settings.autoConnect;
                Tacho_Adjust_CheckBox.IsChecked = snapshot.hold.tachoAdjust;
                Start_CPU_data.Content = snapshot.cpu.monitoring ? "Stop" : "Start";
                ApplyRemoteCpuMetric(snapshot.cpu.temperatureStats, 0, StatCpuTemp, snapshot.settings.averageValues);
                ApplyRemoteCpuMetric(snapshot.cpu.mhzStats, 3, StatCpuClock, snapshot.settings.averageValues);
                ApplyRemoteCpuMetric(snapshot.cpu.loadStats, 6, StatCpuLoad, snapshot.settings.averageValues);

                foreach (PcueFanStatus fan in snapshot.fans)
                {
                    int ch = fan.fan - 1;
                    if (ch < 0 || ch >= 6) continue;
                    Fan_array[ch * 3].Text = fan.rpm.ToString();
                    Fan_array[ch * 3 + 1].Text = Math.Round(fan.min).ToString();
                    Fan_array[ch * 3 + 2].Text = Math.Round(fan.max).ToString();
                    TextBox[] avg = { ed28, ed29, ed30, ed31, ed32, ed33 };
                    avg[ch].Text = Math.Round(fan.average).ToString();
                    Fan_Mode_Controls[ch].SelectedIndex = ModeIndex(fan.mode);
                    if (!remoteSetpointDirty[ch]) Fan_Numeric_Boxes[ch].Value = (uint)Math.Max(0, fan.setpoint);
                }

                ShowTachConnection(snapshot.tachometer.connected, snapshot.tachometer.reconnecting);
                Tach_RPM_Readout.Text = !snapshot.tachometer.connected ? "----"
                    : snapshot.tachometer.rpm.HasValue ? Math.Round(snapshot.tachometer.rpm.Value).ToString()
                    : "no signal";
                Tach_RPM_Readout.Foreground = snapshot.tachometer.connected && !snapshot.tachometer.rpm.HasValue
                    ? UpdateAlertBrush : UpdateInfoBrush;
                Tach_Battery_Label.Visibility = snapshot.tachometer.batteryLow
                    ? Visibility.Visible : Visibility.Collapsed;
                Tach_Fan_Assign.SelectedIndex = snapshot.tachometer.assignedFan ?? 0;
                ShowTachSource(snapshot.tachometer.source ?? PcueTachSources.Hid);
                ShowTachDetail(snapshot.tachometer.detail);

                Hold_Status_Label.Text = !string.IsNullOrWhiteSpace(snapshot.hold.display)
                    ? snapshot.hold.display
                    : snapshot.hold.status + (snapshot.hold.running
                        ? "  target " + snapshot.hold.target + " RPM" +
                          (snapshot.hold.duty.HasValue ? " @ " + snapshot.hold.duty.Value + "%" : "")
                        : "");
                Hold_Status_Label.Foreground = string.Equals(snapshot.hold.status, "Fault", StringComparison.OrdinalIgnoreCase)
                    ? UpdateAlertBrush
                    : string.Equals(snapshot.hold.status, "Stable", StringComparison.OrdinalIgnoreCase)
                        ? System.Windows.Media.Brushes.Lime : UpdateInfoBrush;
            }
            finally { remoteSnapshotApplying = false; }
        }

        private void ApplyRemoteCpuMetric(PcueMetricStatus metric, int currentIndex, int series, bool average)
        {
            if (metric == null) return;
            CPU_array[currentIndex].Text = FormatStat(series, metric.current);
            CPU_array[currentIndex + 1].Text = average
                ? metric.average.ToString("0.#") : FormatStat(series, metric.min);
            CPU_array[currentIndex + 2].Text = FormatStat(series, metric.max);
        }

        private static int ModeIndex(string mode)
        {
            switch ((mode ?? "").Trim().ToLowerInvariant())
            {
                case "3pin": return 1;
                case "4pin": return 2;
                case "disconnect": return 3;
                default: return 0;
            }
        }

        private void SetRemoteClientError(string text)
        {
            if (!IsRemoteMode) return;
            Remote_Client_Status_Label.Text = "● " + text;
            Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
            SetRemoteActionControlsEnabled(false);
        }

        private void ShowRemoteActionResult(PcueApiActionResponse result, string successText = null)
        {
            if (!IsRemoteMode) return;
            if (result == null || !result.ok)
            {
                Remote_Client_Status_Label.Text = "● " + (result?.error ?? "Remote pCUE did not return a result.");
                Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
                SetRemoteActionControlsEnabled(remoteClient.IsConnected);
                return;
            }
            if (!string.IsNullOrWhiteSpace(successText))
            {
                Remote_Client_Status_Label.Text = "● " + successText;
                Remote_Client_Status_Label.Foreground = System.Windows.Media.Brushes.Lime;
            }
        }
        #endregion

        //Command-line driven so nothing is persistently exposed and no token is ever written to disk:
        //   pCUE.exe --remote
        //   pCUE.exe --remote --remote-prefix=http://+:5056/ --remote-token=SECRET
        //   pCUE.exe --debug            (verbose log + log file)
        private void StartRemoteControlIfRequested()
        {
            bool debug = false;

            //Command-line flags are still honoured (handy for a one-off run), but the normal way to
            //turn remote control on is the Remote checkbox in the UI, which persists.
            foreach (string raw in Environment.GetCommandLineArgs())
            {
                string a = raw.Trim();
                if (a.Equals("--debug", StringComparison.OrdinalIgnoreCase)) debug = true;
                else if (a.Equals("--remote", StringComparison.OrdinalIgnoreCase))
                    Properties.Settings.Default.Remote_Enabled = true;
                else if (a.StartsWith("--remote-port=", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(a.Substring("--remote-port=".Length), out int p))
                        Properties.Settings.Default.Remote_Port = p;
                    Properties.Settings.Default.Remote_Enabled = true;
                }
                else if (a.StartsWith("--remote-token=", StringComparison.OrdinalIgnoreCase))
                {
                    // Sealed immediately: a later Settings.Save persists the DPAPI form, never plaintext.
                    Properties.Settings.Default.Remote_Token = ProtectedToken.Protect(a.Substring("--remote-token=".Length));
                    Properties.Settings.Default.Remote_Enabled = true;
                }
            }

            //Debug logging is also a persisted UI option; the flag just forces it on.
            if (debug || Properties.Settings.Default.Debug_Logging)
            {
                AppLog.Level = LogLevel.Debug;
                AppLog.EnableFile();
            }
            AppLog.Info("pCUE " + AppUpdateService.InstalledVersion + " starting" +
                        (AppLog.Level == LogLevel.Debug ? " (debug logging on)" : ""));

            //Restore the UI to the saved state, then start the server if it was left enabled.
            Remote_Port_Box.Text = Properties.Settings.Default.Remote_Port.ToString();
            Remote_Token_Box.Password = ProtectedToken.Unprotect(Properties.Settings.Default.Remote_Token);
            Debug_Log_CheckBox.IsChecked = AppLog.Level == LogLevel.Debug;
            Remote_Enable_CheckBox.IsChecked = Properties.Settings.Default.Remote_Enabled;   //fires the handler
        }

        //Start/stop the remote API + discovery beacon to match the checkbox, and report the URL the
        //user should connect to. Called from the checkbox handler and at start-up.
        private void ApplyRemoteControlState()
        {
            bool wanted = Remote_Enable_CheckBox.IsChecked == true;

            //Always tear down first so a port/token edit takes effect on the next tick.
            try { remoteServer?.Dispose(); } catch (Exception ex) { AppLog.Warn("Remote stop failed: " + ex.Message); }
            try { discoveryBeacon?.Dispose(); } catch (Exception ex) { AppLog.Warn("Beacon stop failed: " + ex.Message); }
            remoteServer = null;
            discoveryBeacon = null;

            if (!wanted)
            {
                SetRemoteStatus("● Off", System.Windows.Media.Brushes.Gainsboro);
                return;
            }

            if (!int.TryParse(Remote_Port_Box.Text.Trim(), out int port) || port < 1 || port > 65535)
            {
                SetRemoteStatus("● Bad port", UpdateAlertBrush);
                return;
            }

            string token = Remote_Token_Box.Password ?? "";

            //With no token pCUE refuses every non-loopback request, so binding to all interfaces
            //would be pointless as well as risky - stay on loopback until a token is set.
            string prefix = string.IsNullOrEmpty(token)
                ? "http://127.0.0.1:" + port + "/"
                : "http://+:" + port + "/";

            try
            {
                remoteServer = new RemoteControlServer(this, prefix, token);
                remoteServer.Start();

                discoveryBeacon = new DiscoveryBeacon(port, !string.IsNullOrEmpty(token));
                discoveryBeacon.Start();

                string where = string.IsNullOrEmpty(token)
                    ? "● Local only :" + port
                    : "● LAN " + LocalIPv4() + ":" + port;
                SetRemoteStatus(where, System.Windows.Media.Brushes.Lime);
                AppLog.Info("Remote control enabled on " + prefix +
                            (string.IsNullOrEmpty(token) ? " (loopback only - set a token for LAN access)" : " (token required)"));
            }
            catch (Exception ex)
            {
                remoteServer = null;
                discoveryBeacon = null;
                Remote_Enable_CheckBox.IsChecked = false;
                SetRemoteStatus("● Failed", UpdateAlertBrush);
                AppLog.Error("Remote control could not start: " + ex.Message);
                MessageBox.Show("Remote control could not start:\n\n" + ex.Message +
                    "\n\nA LAN port may need to be allowed through the firewall (TCP " +
                    "5056 for the API, UDP 5057 for discovery).",
                    "pCUE", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void Remote_Settings_Changed(object sender, RoutedEventArgs e)
        {
            if (Remote_Port_Box == null || Remote_Token_Box == null) return;   //still loading XAML

            //The HTTP server always exposes this pCUE instance's local hardware. Client mode turns
            //it off in ApplyTargetModeUi, and must not allow a late LostFocus event to restart it.
            if (IsRemoteMode)
            {
                Remote_Enable_CheckBox.IsChecked = false;
                ApplyRemoteControlState();
                return;
            }

            Properties.Settings.Default.Remote_Enabled = Remote_Enable_CheckBox.IsChecked == true;
            if (int.TryParse(Remote_Port_Box.Text.Trim(), out int port) && port > 0 && port < 65536)
                Properties.Settings.Default.Remote_Port = port;
            Properties.Settings.Default.Remote_Token = ProtectedToken.Protect(Remote_Token_Box.Password ?? "");
            Properties.Settings.Default.Save();

            ApplyRemoteControlState();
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

        private void SetRemoteStatus(string text, System.Windows.Media.Brush brush)
        {
            Remote_Status_Label.Text = text;
            Remote_Status_Label.Foreground = brush;
            Remote_Status_Label.ToolTip = remoteServer != null
                ? "API: " + remoteServer.Prefix + "   Discovery: UDP 5057"
                : text;
        }

        /// <summary>Best-effort primary IPv4, just for display.</summary>
        private static string LocalIPv4()
        {
            try
            {
                using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                    System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                s.Connect("8.8.8.8", 65530);   //no traffic is sent; this just selects a route
                return ((System.Net.IPEndPoint)s.LocalEndPoint).Address.ToString();
            }
            catch { return Environment.MachineName; }
        }
        #endregion

        #region Closed-loop RPM hold
        //Prefer the assigned external tachometer, preserving the existing Commander fallback.
        //Read it directly so reassignments and expired readings cannot survive in the display cache.
        private double? ReadHeldFanRpm(int ch)
        {
            if (ch < 0 || ch > 5) return null;
            if (ch == tachAssignedChannel)
            {
                double? tachRpm = bench_tach?.ReadRpm();
                if (tachRpm.HasValue) return tachRpm.Value > 0 ? tachRpm : null;
            }

            lock (fanRpmLock)
            {
                if (latestFanRpmUtc == DateTime.MinValue) return null;
                //The poll loop runs every 500 ms; anything older than 2 s means it has stalled.
                if ((DateTime.UtcNow - latestFanRpmUtc).TotalMilliseconds > 2000) return null;
                int rpm = latestCommanderRpm[ch];
                return rpm > 0 ? (double?)rpm : null;
            }
        }

        //True while the RPM poll loop is delivering fresh samples, whatever their VALUE. This is the
        //"can this fan be measured at all" test, as opposed to ReadHeldFanRpm's "is it turning right
        //now" - a stopped fan is a perfectly normal starting point for the hold, which spins it up.
        private bool HasFreshRpmSource(int channel)
        {
            if (channel == tachAssignedChannel && bench_tach?.ReadRpm() != null) return true;
            lock (fanRpmLock)
            {
                if (latestFanRpmUtc == DateTime.MinValue) return false;
                return (DateTime.UtcNow - latestFanRpmUtc).TotalMilliseconds <= 2000;
            }
        }

        //Start the closed loop on a channel. Reports why it cannot start rather than failing quietly.
        //Called from Set Speed (the normal route) and from the remote API.
        private void StartRpmHold(int channel, double targetRpm)
        {
            try { StartRpmHoldCore(channel, targetRpm); }
            catch (Exception ex)
            {
                AppLog.Error("Could not start RPM hold: " + ex.Message);
                SetHoldStatus("Could not start: " + ex.Message, UpdateAlertBrush);
            }
        }

        private void StartRpmHoldCore(int channel, double targetRpm)
        {
            if (AcquisitionLeased) { SetHoldStatus(AcquisitionBusy, UpdateAlertBrush); return; }
            //A hold started now would read the meter that is about to be replaced.
            if (tachSourceSwitching) { SetHoldStatus(TachSwitchPending, UpdateAlertBrush); return; }
            if (channel < 0 || channel > 5) { SetHoldStatus("Pick a fan first.", UpdateAlertBrush); return; }
            if (!Corsair_Commander_Connected) { SetHoldStatus("Open the Commander PRO first.", UpdateAlertBrush); return; }

            StopRpmHold("replacement hold");
            var runConfig = holdConfig.CopyValidated();
            holdChannel = channel;

            //Refuse only when nothing is measuring at all. A STOPPED fan reads 0, which
            //ReadHeldFanRpm reports as "no reading" - and refusing on that deadlocked the app: no
            //duty was written, so the fan could not start, so the reading stayed 0, so every later
            //Set Speed was refused too. The fan became unrecoverable from the UI until the user
            //unticked the checkbox, and the message blamed the tachometer, which was fine.
            //The loop applies its start duty and waits SettleDelayMs before its first sample, which
            //is ample for a fan to spin up; if the channel genuinely cannot be measured it stops
            //itself on consecutive bad samples and leaves the fan running rather than stopped.
            if (!HasFreshRpmSource(channel))
            {
                SetHoldStatus("No RPM readings for Fan #" + (channel + 1) +
                              " - connect the tachometer and point it at this fan.", UpdateAlertBrush);
                holdChannel = -1;
                return;
            }

            //Start from the duty the fan is ALREADY running at. With a fixed 40% start, asking for
            //400 RPM while the fan sat at 350 first threw it up past 1100 RPM and then needed about
            //seven coarse steps to walk back down - roughly half a minute of travel for a 50 RPM
            //change. Starting where the fan is makes a small change a couple of 1% steps.
            int knownDuty = commander.LastCommandedDuty(channel);
            int reportedDuty = commander.ReadFanPower(channel);

            //A 0 read-back while pCUE has no tracked duty AND the fan is turning is suspicious -
            //a spinning fan at a real 0% duty is not physically plausible - so retry once before
            //degrading to the 40% kick (a failed READ_FAN_POWER used to look identical to a
            //genuine 0% and kicked a perfectly good fan).
            bool suspiciousRead = knownDuty < 0 && reportedDuty == 0 && ReadHeldFanRpm(channel) != null;
            if (suspiciousRead)
            {
                reportedDuty = commander.ReadFanPower(channel);
                AppLog.Warn("HOLD start duty: Commander reported 0% with the fan turning - re-read gave " +
                            reportedDuty + "%");
            }

            //Both sources are logged every time, not just the one used: it is the only way to see
            //the device read-back agreeing (or not) with what pCUE believes it commanded.
            AppLog.Info("HOLD start duty: pCUE tracked=" + (knownDuty < 0 ? "none" : knownDuty + "%") +
                        ", Commander reports=" + reportedDuty + "%");

            //Prefer what pCUE commanded; fall back to what the Commander reports. The device keeps
            //its duty across an app restart but pCUE's memory does not, so without the read-back the
            //FIRST hold of every session ignored a perfectly good running fan and kicked it to 40%.
            //A failed read returns 0 and simply degrades to that same kick.
            int startFrom = knownDuty >= 0 ? knownDuty : reportedDuty;

            if (ReadHeldFanRpm(channel) != null && startFrom > 0)
            {
                runConfig.StartDuty = Math.Max(runConfig.MinDuty, Math.Min(runConfig.MaxDuty, startFrom));
                runConfig.StartDutyIsCurrent = runConfig.StartDuty == startFrom;
            }
            else
            {
                if (suspiciousRead && reportedDuty == 0)
                    AppLog.Warn("HOLD starting from " + HoldKickStartDuty + "% kick: both duty reads returned 0 " +
                                "while the fan was turning - check the channel.");
                runConfig.StartDuty = Math.Max(runConfig.MinDuty, Math.Min(runConfig.MaxDuty, HoldKickStartDuty));
                runConfig.StartDutyIsCurrent = false;
            }

            holdConfig.TargetRpm = targetRpm;
            runConfig.TargetRpm = targetRpm;

            rpmHold = new FanRpmHoldController(
                duty =>
                {
                    //A rejected write must stop the loop rather than let it steer blindly:
                    //the controller catches this and faults out with the reason.
                    if (!Commander_Pro_Set_Fan_Power(channel, duty))
                        throw new InvalidOperationException(
                            "Commander PRO rejected the duty write for fan " + (channel + 1) + ".");
                },
                () => ReadHeldFanRpm(channel),
                () => Corsair_Commander_Connected);

            rpmHold.SnapshotUpdated += Rpm_Hold_SnapshotUpdated;
            rpmHold.StatusChanged += Rpm_Hold_StatusChanged;

            try
            {
                rpmHold.StartAsync(runConfig);
                SetHoldStatus("Holding Fan #" + (channel + 1) + " at " + targetRpm.ToString("0") + " RPM...", UpdateInfoBrush);
            }
            catch (Exception ex)
            {
                AppLog.Error("Could not start RPM hold: " + ex.Message);
                SetHoldStatus("Could not start: " + ex.Message, UpdateAlertBrush);
            }
        }

        //Unticking hands the fan back to plain duty control; the fan keeps its current duty until
        //the next Set Speed, rather than jumping.
        private async void Tacho_Adjust_Changed(object sender, RoutedEventArgs e)
        {
            if (remoteSnapshotApplying) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.SetTachoAdjustAsync(Tacho_Adjust_CheckBox.IsChecked == true));
                return;
            }

            Properties.Settings.Default.Tacho_Adjust = Tacho_Adjust_CheckBox.IsChecked == true;
            Properties.Settings.Default.Save();

            if (Tacho_Adjust_CheckBox.IsChecked != true)
            {
                StopRpmHold("tacho adjust switched off");
                SetHoldStatus("", UpdateInfoBrush);
            }
        }

        private void Rpm_Hold_SnapshotUpdated(object sender, FanHoldSnapshot s)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (IsRemoteMode || !ReferenceEquals(sender, rpmHold)) return;
                    string text = s.Status + "  " + Math.Round(s.FilteredRpm) + " RPM @ " + s.Duty + "%";
                    if (!string.IsNullOrEmpty(s.Note)) text += "  (" + s.Note + ")";
                    SetHoldStatus(text, s.Status == FanHoldStatus.Fault ? UpdateAlertBrush
                                      : s.Status == FanHoldStatus.Stable ? System.Windows.Media.Brushes.Lime
                                      : UpdateInfoBrush);
                }));
            }
            catch (Exception ex) { Debug.WriteLine("pCUE: hold snapshot dispatch failed: " + ex.Message); }
        }

        private void Rpm_Hold_StatusChanged(object sender, FanHoldStatus status)
        {
            //The snapshot handler already paints the status line; nothing else to switch now that
            //the loop is driven by the normal Set Speed button rather than its own toggle.
            AppLog.Debug("HOLD status -> " + status);
        }

        private void SetHoldStatus(string text, System.Windows.Media.Brush brush)
        {
            Hold_Status_Label.Text = text;
            Hold_Status_Label.Foreground = brush;
            Hold_Status_Label.ToolTip = text;
        }

        //Cancel future writes before a manual command or a replacement hold can take over.
        private void StopRpmHold(string why)
        {
            if (rpmHold == null) return;
            if (rpmHold.IsRunning)
            {
                rpmHold.Stop();
                Debug.WriteLine("pCUE: RPM hold stopped (" + why + ").");
            }
        }
        #endregion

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

        #region Bench Tachometer (USB-HID meter or RPM Logger optical tachometer)
        private static IBenchTachometer CreateTachometer(string source) =>
            source == PcueTachSources.Optical ? new OpticalTachometer() : (IBenchTachometer)new HidTachometer();

        private static string SourceOf(IBenchTachometer tach) =>
            tach is OpticalTachometer ? PcueTachSources.Optical : PcueTachSources.Hid;

        private string LocalTachSource => SourceOf(bench_tach);

        //Selector index of a source value: 0 = the HID meter, 1 = optical, -1 = not a source.
        private static int TachSourceIndex(string source) =>
            source == PcueTachSources.Optical ? 1 : source == PcueTachSources.Hid ? 0 : -1;

        //Choose which meter feeds the panel. Read from the sender so the SelectionChanged raised
        //during XAML initialisation, before the tachometer exists, is ignored safely.
        private async void Tach_Source_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string source = ((ComboBox)sender).SelectedIndex == 1 ? PcueTachSources.Optical : PcueTachSources.Hid;
            if (remoteSnapshotApplying || tachSourceShowing || bench_tach == null) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                PcueApiActionResponse result = await remoteClient.SetTachSourceAsync(source);
                ShowRemoteActionResult(result);
                //Shown at once rather than left to the next snapshot, which may never come if the link
                //dropped with the request.
                if (result == null || !result.ok)
                    ShowTachSource(lastRemoteSnapshot?.tachometer?.source ?? PcueTachSources.Hid);
                return;
            }

            string refused = await SwitchTachSourceAsync(source);
            if (refused == null) return;
            ShowTachSource(LocalTachSource);
            SetHoldStatus(refused, UpdateAlertBrush);
        }

        //Moves the selector without treating the move as a request.
        private void ShowTachSource(string source)
        {
            tachSourceShowing = true;
            try { Tach_Source_Combo.SelectedIndex = TachSourceIndex(source); }
            finally { tachSourceShowing = false; }
        }

        //Swaps the meter behind the panel; returns why it was refused, or null. The new meter starts
        //disconnected: connecting is the operator's explicit step, as at start-up. A running hold
        //stops, because its feedback is about to change identity.
        private async Task<string> SwitchTachSourceAsync(string source)
        {
            if (tachSourceSwitching) return TachSwitchPending;
            if (source == LocalTachSource) return null;
            //Refused before the hold is stopped; the actor below is what actually decides.
            if (AcquisitionLeased) return AcquisitionBusy;
            tachSourceSwitching = true;
            try
            {
                StopRpmHold("tachometer source changed");
                IBenchTachometer next = CreateTachometer(source);
                IBenchTachometer previous = null;
                //Swapped on the acquisition actor's own thread, which also admits leases, so a lease can
                //never be admitted against one meter and then read the other.
                bool swapped;
                try { swapped = await acquisition.RunWhileIdleAsync(() => { previous = bench_tach; bench_tach = next; }); }
                catch (ObjectDisposedException) { swapped = false; }
                if (!swapped)
                {
                    next.Dispose();
                    return AcquisitionBusy;
                }

                previous.ConnectionChanged -= Bench_Tach_ConnectionChanged;
                previous.Dispose();
                next.ConnectionChanged += Bench_Tach_ConnectionChanged;
                //The HID meter's low-battery latch must not carry over to a meter without a battery.
                tachBatteryWarned = false;
                tachBatteryLowSeen = false;
                Bench_Tach_ConnectionChanged(next, false);
                ShowTachSource(source);
                AppLog.Info("Tachometer source: " + next.Name + ".");
                try
                {
                    Properties.Settings.Default.Tach_Source = source;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex) { AppLog.Warn("Could not save the tachometer source: " + ex.Message); }
                return null;
            }
            finally { tachSourceSwitching = false; }
        }

        //While a meter waits for its device to come back the button offers Disconnect, which is the
        //one way to give up on that device.
        private void ShowTachConnection(bool connected, bool reconnecting)
        {
            Tach_Connect_Button.Content = connected || reconnecting ? "Disconnect" : "Connect Tach";
            //Same wording and colours as the Commander PRO status line above; yellow while waiting.
            Tach_Status_Label.Text = connected ? "● Connected" : reconnecting ? "● Reconnecting" : "● Disconnected";
            Tach_Status_Label.Foreground = connected ? System.Windows.Media.Brushes.Lime
                : reconnecting ? UpdateAlertBrush : System.Windows.Media.Brushes.Gainsboro;
        }

        private void ShowTachDetail(string detail)
        {
            Tach_Detail_Label.Text = detail ?? "";
            Tach_Detail_Label.ToolTip = string.IsNullOrEmpty(detail) ? null : detail;
        }

        //Connect / disconnect the external bench tachometer.
        private async void Tach_Connect_Button_Click(object sender, RoutedEventArgs e)
        {
            if (AcquisitionLeased) { SetHoldStatus(AcquisitionBusy, UpdateAlertBrush); return; }
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                //A remote meter waiting for its device shows Disconnect, so the click must give up on it.
                PcueTachometerStatus remoteTach = lastRemoteSnapshot?.tachometer;
                bool active = remoteTach != null && (remoteTach.connected || remoteTach.reconnecting);
                ShowRemoteActionResult(await remoteClient.SetTachConnectedAsync(!active),
                                       active ? "Remote tachometer disconnected" : "Remote tachometer connected");
                return;
            }

            if (tachSourceSwitching) { SetHoldStatus(TachSwitchPending, UpdateAlertBrush); return; }
            IBenchTachometer tach = bench_tach;
            try
            {
                if (!tach.IsConnected && !tach.IsReconnecting) tach.Connect();   //ConnectionChanged updates the UI
                else tach.Disconnect();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("pCUE: tach connect/disconnect failed: " + ex.Message);
                Tach_Status_Label.Text = "● Not found";
                Tach_Status_Label.Foreground = UpdateAlertBrush;   //yellow, not orange - orange is unreadable down here
                MessageBox.Show(ex.Message, "Bench Tachometer", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        //Choose which fan the tachometer feeds. Index 0 = None; 1..6 = Fan #1..#6.
        //Read from the sender so an early SelectionChanged (during XAML init) can't NRE on the field.
        private async void Tach_Fan_Assign_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int sel = ((ComboBox)sender).SelectedIndex;

            if (remoteSnapshotApplying) return;
            if (IsRemoteMode)
            {
                if (!remoteClient.IsConnected) { SetRemoteClientError("Remote pCUE is not connected."); return; }
                ShowRemoteActionResult(await remoteClient.SetTachAssignmentAsync(sel));
                return;
            }

            int channel = (sel >= 1 && sel <= 6) ? (sel - 1) : -1;
            if (AcquisitionLeased && channel != tachAssignedChannel)
            {
                Tach_Fan_Assign.SelectedIndex = tachAssignedChannel + 1;
                SetHoldStatus(AcquisitionBusy, UpdateAlertBrush); return;
            }
            if (channel != tachAssignedChannel) StopRpmHold("tachometer assignment changed");
            tachAssignedChannel = channel;
        }

        //Refresh the tach panel from the SAME freshness rule the fan column uses (ReadRpm() returns
        //null once the meter's reading is no longer fresh). Driven by the 500 ms UI timer rather than
        //a driver event, because a meter that is still attached but has stopped sending (auto
        //power-off, blocked beam) raises none: the last RPM would stay on screen forever,
        //contradicting the fan column and inviting the operator to record a dead instrument's reading.
        private void Update_Tach_Panel()
        {
            IBenchTachometer tach = bench_tach;
            if (tach == null || Tach_RPM_Readout == null) return;
            ShowTachDetail(tach.Detail);

            if (!tach.IsConnected)
            {
                Tach_RPM_Readout.Text = "----";
                Tach_Battery_Label.Visibility = Visibility.Collapsed;
                tachBatteryWarned = false;      //re-arm the warning for the next session
                tachBatteryLowSeen = false;     //changing the cell power-cycles the meter, so this
                                                //is exactly where a fresh battery clears the label
                return;
            }

            double? rpm = tach.ReadRpm();
            if (rpm.HasValue)
            {
                Tach_RPM_Readout.Text = Math.Round(rpm.Value).ToString();
                Tach_RPM_Readout.Foreground = UpdateInfoBrush;
            }
            else
            {
                //Connected but no fresh frame - say so instead of showing a stale number.
                Tach_RPM_Readout.Text = "no signal";
                Tach_RPM_Readout.Foreground = UpdateAlertBrush;
            }

            //Battery state is shown whenever the meter is connected, INDEPENDENT of whether a
            //reading is fresh. Tying it to a fresh reading hid the warning in exactly the case
            //that matters: a battery flat enough to stop the meter sending frames.
            bool low = tach.BatteryLow;
            if (low) tachBatteryLowSeen = true;
            Tach_Battery_Label.Visibility = tachBatteryLowSeen ? Visibility.Visible : Visibility.Collapsed;

            if (low && !tachBatteryWarned)
            {
                tachBatteryWarned = true;
                AppLog.Warn("Tachometer battery is LOW - readings may stop or drift. Replace it.");

                //Say it once per connection, and not from inside this timer tick: a modal dialog
                //here would stall the UI timer that drives the whole panel.
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    //The source may have changed while this waited: warn only about the meter in use.
                    if (tach != bench_tach) return;
                    MessageBox.Show(
                        "The bench tachometer reports a LOW BATTERY.\n\n" +
                        "Replace it before trusting these readings - a flat battery makes the meter " +
                        "drift and then stop sending, which will also stall any RPM hold that is " +
                        "using it for feedback.",
                        "pCUE - tachometer battery low", MessageBoxButton.OK, MessageBoxImage.Warning);
                }));
            }
            //Deliberately NOT re-armed when the flag merely goes clear again. It flickers, and
            //re-arming on every dip would fire the modal dialog over and over on one tired cell.
            //Disconnecting the meter re-arms it, so fresh cells still get a fresh warning.
        }

        //Connection state -> update the button caption and status line. Taken from the meter when the
        //update runs, not from the event: events from its worker thread can queue up, and a late one
        //from a meter that has since been swapped out must not touch the panel at all.
        private void Bench_Tach_ConnectionChanged(object sender, bool connected)
        {
            var tach = (IBenchTachometer)sender;
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (IsRemoteMode || tach != bench_tach) return;
                    bool live = tach.IsConnected;
                    ShowTachConnection(live, tach.IsReconnecting);
                    if (!live)
                    {
                        Tach_RPM_Readout.Text = "----";
                        Tach_RPM_Readout.Foreground = UpdateInfoBrush;
                        Tach_Battery_Label.Visibility = Visibility.Collapsed;
                    }
                }));
            }
            catch (Exception ex) { Debug.WriteLine("pCUE: tach connection UI dispatch failed: " + ex.Message); }
        }
        #endregion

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

    }
}

