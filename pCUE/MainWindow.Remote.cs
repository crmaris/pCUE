using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace pCUE
{
    public partial class MainWindow
    {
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

                CpuReading cpuSnap = cpuMonitor != null ? cpuMonitor.Latest : default;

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
                            current = cpuSnap.Temperature,
                            min = stats.Min(StatCpuTemp),
                            max = stats.Max(StatCpuTemp),
                            average = stats.Average(StatCpuTemp),
                        },
                        mhzStats = new PcueMetricStatus
                        {
                            current = cpuSnap.Clock,
                            min = stats.Min(StatCpuClock),
                            max = stats.Max(StatCpuClock),
                            average = stats.Average(StatCpuClock),
                        },
                        loadStats = new PcueMetricStatus
                        {
                            current = cpuSnap.Load,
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
        #endregion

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
                localUi.Modes[i] = Fan_Mode_Controls[i].SelectedIndex;
                localUi.Setpoints[i] = Fan_Numeric_Boxes[i].Value;
            }
            localUi.Sync = Sync_Fans_CheckBox.IsChecked == true;
            localUi.Average = AVG_values.IsChecked == true;
            localUi.AutoStart = autostartCheckBox.IsChecked == true;
            localUi.AutoConnect = Auto_Connect_CheckBox.IsChecked == true;
            localUi.TachoAdjust = Tacho_Adjust_CheckBox.IsChecked == true;
            localUi.CommanderConnected = Corsair_Commander_Connected;
            localUi.CpuMonitoring = CpuDataTimer.Enabled;
            localUi.TachConnected = bench_tach != null && bench_tach.IsConnected;
            localUi.RemoteEnabled = Remote_Enable_CheckBox.IsChecked == true;
            localUi.CommanderFirmware = Commander_SN.Text;
            localUi.HoldDisplay = Hold_Status_Label.Text;
            localUi.TachAssignment = Tach_Fan_Assign.SelectedIndex;
            localUi.Saved = true;
        }

        private void RestoreLocalUiState()
        {
            remoteSnapshotApplying = true;
            try
            {
                if (localUi.Saved)
                {
                    Sync_Fans_CheckBox.IsChecked = false;
                    for (int i = 0; i < 6; i++)
                    {
                        Fan_Mode_Controls[i].SelectedIndex = localUi.Modes[i];
                        Fan_Numeric_Boxes[i].Value = localUi.Setpoints[i];
                    }
                    Sync_Fans_CheckBox.IsChecked = localUi.Sync;
                    AVG_values.IsChecked = localUi.Average;
                    autostartCheckBox.IsChecked = localUi.AutoStart;
                    Auto_Connect_CheckBox.IsChecked = localUi.AutoConnect;
                    autoConnectEnabled = localUi.AutoConnect;
                    Tacho_Adjust_CheckBox.IsChecked = localUi.TachoAdjust;
                    Tach_Fan_Assign.SelectedIndex = localUi.TachAssignment;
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
                CpuReading cpuRestored = cpuMonitor != null ? cpuMonitor.Latest : default;
                CPU_array[0].Text = cpuRestored.Temperature.ToString("0.0");
                CPU_array[3].Text = cpuRestored.Clock.ToString("N1");
                CPU_array[6].Text = cpuRestored.Load.ToString("N1");
                RenderCpuMinMaxColumns();
                Commander_SN.Text = localUi.CommanderFirmware ?? "";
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
                Hold_Status_Label.Text = localUi.HoldDisplay ?? "";

                if (localUi.Saved)
                {
                    if (localUi.CpuMonitoring)
                    {
                        CpuDataTimer.Start();
                        Start_CPU_data.Content = "Stop";
                    }
                    if (localUi.CommanderConnected && !Corsair_Commander_Connected)
                        Open_Corsair_Commander_Click(this, null);
                    if (localUi.TachConnected && bench_tach != null && !bench_tach.IsConnected)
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
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
                SetRemoteActionControlsEnabled(true);
                RestoreLocalUiState();
                if (localUi.Saved) Remote_Enable_CheckBox.IsChecked = localUi.RemoteEnabled;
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
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
            Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
            Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
                    Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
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
                string connectedText = "● Connected to " + (snapshot.machine ?? remoteClient.Endpoint) +
                                       " — pCUE " + snapshot.version;
                Remote_Client_Status_Label.Text = connectedText;
                Remote_Client_Status_Label.Foreground = System.Windows.Media.Brushes.Lime;
                Remote_Client_Status_Label.ToolTip = connectedText;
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

        //Surface stale SSE telemetry once >= 3 s pass without a fresh snapshot, before the
        //client's 15 s hard inactivity disconnect tears down the link.
        private void UpdateRemoteStalenessUi()
        {
            if (!IsRemoteMode || remoteClient == null || !remoteClient.IsConnected) return;
            string stale = RemoteTelemetryFreshness.FormatStaleSuffix(remoteClient.LastSnapshotUtc, DateTime.UtcNow);
            if (stale == null) return;

            string hostLabel = lastRemoteSnapshot?.machine ?? remoteClient.Endpoint;
            string versionSuffix = !string.IsNullOrEmpty(lastRemoteSnapshot?.version)
                ? " — pCUE " + lastRemoteSnapshot.version
                : "";
            string text = "● Connected to " + hostLabel + versionSuffix + stale;
            Remote_Client_Status_Label.Text = text;
            Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
            Remote_Client_Status_Label.ToolTip = text;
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
            Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
            SetRemoteActionControlsEnabled(false);
        }

        private void ShowRemoteActionResult(PcueApiActionResponse result, string successText = null)
        {
            if (!IsRemoteMode) return;
            if (result == null || !result.ok)
            {
                Remote_Client_Status_Label.Text = "● " + (result?.error ?? "Remote pCUE did not return a result.");
                Remote_Client_Status_Label.Foreground = UpdateAlertBrush;
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
                SetRemoteActionControlsEnabled(remoteClient.IsConnected);
                return;
            }
            if (!string.IsNullOrWhiteSpace(successText))
            {
                Remote_Client_Status_Label.Text = "● " + successText;
                Remote_Client_Status_Label.Foreground = System.Windows.Media.Brushes.Lime;
                Remote_Client_Status_Label.ToolTip = Remote_Client_Status_Label.Text;
            }
        }
        #endregion

        #region Remote control server & discovery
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
    }
}
