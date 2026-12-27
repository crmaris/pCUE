using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace pCUE
{
    public partial class MainWindow
    {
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
    }
}
