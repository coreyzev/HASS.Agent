using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Text;
using HASS.Agent.Functions;
using HASS.Agent.Sensors;
using HASS.Agent.Shared.Enums;
using HASS.Agent.Shared.HomeAssistant.Sensors.GeneralSensors.SingleValue;
using HASS.Agent.Shared.Managers;
using HASS.Agent.Shared.Managers.Audio;
using Microsoft.Win32;
using Serilog;

namespace HASS.Agent.Managers
{
    internal static class SystemStateManager
    {
        /// <summary>
        /// The pointer to unregister the monitor power notifications
        /// </summary>
        internal static IntPtr UnRegPowerNotify { get; set; } = IntPtr.Zero;

        /// <summary>
        /// Notes the last time something happened to the system's state, eg. user logged on, session locked, etc
        /// </summary>
        internal static DateTime LastSystemStateChange { get; private set; } = DateTime.Now;

        /// <summary>
        /// Contains the last event that happened to the system, eg. user logged on, session locked, etc
        /// </summary>
        private static SystemStateEvent s_lastSystemStateEvent = SystemStateEvent.ApplicationStarted;
        internal static SystemStateEvent LastSystemStateEvent
        {
            get => s_lastSystemStateEvent;
            private set
            {
                s_lastSystemStateEvent = value;
                LastEventOccurrence[s_lastSystemStateEvent] = DateTime.Now;
            }
        }

        /// <summary>
        /// Contains the key value pair with SystemStateEvent and the last time it occurred
        /// </summary>
        public static Dictionary<SystemStateEvent, DateTime> LastEventOccurrence = new();

        /// <summary>
        /// Contains the last event that happened to the monitors, eg. power on
        /// </summary>
        internal static MonitorPowerEvent LastMonitorPowerEvent { get; private set; } = MonitorPowerEvent.Unknown;

        /// <summary>
        /// Initializes the systemstate manager and binds to Windows' event announcements
        /// </summary>
        internal static async void Initialize()
        {
            LastSystemStateEvent = SystemStateEvent.ApplicationStarted;
            await Task.Run(Monitor);
        }

        /// <summary>
        /// Neatly closes all event handlers
        /// </summary>
        internal static void Stop()
        {
            // unbind all events
            SystemEvents.SessionSwitch -= SystemEventsOnSessionSwitch;

            // unregister monitor power notifications
            NativeMethods.UnregisterPowerSettingNotification(UnRegPowerNotify);
        }

        /// <summary>
        /// Sends the event and goes offline, waits for it because Windows suspends or closes us right after
        /// </summary>
        private static void AnnounceHalt(SystemStateEvent systemStateEvent)
        {
            // suspending can reach us twice, as a broadcast and because we registered for it
            if (SharedSystemStateManager.UnreportedEvent == systemStateEvent) return;

            Log.Information("[SYSTEMSTATE] Session halting: {event}", systemStateEvent);
            LastSystemStateEvent = systemStateEvent;
            SharedSystemStateManager.SetSystemStateEvent(systemStateEvent, true);
            Task.Run(() => Variables.MqttManager.AnnounceAvailabilityAsync(true)).Wait(1500);
        }

        /// <summary>
        /// Checks Windows' log for a restart, and waits up to two seconds because it can be late
        /// </summary>
        private static SystemStateEvent GetShutdownEvent()
        {
            if (!Variables.MqttManager.IsConnected() || !Variables.SingleValueSensors.OfType<LastSystemStateChangeSensor>().Any()) return SystemStateEvent.SystemShutdown;

            try
            {
                // the restart that started us doesn't count
                using var process = Process.GetCurrentProcess();
                var started = process.StartTime.ToUniversalTime();
                var since = DateTime.UtcNow.AddMinutes(-2);
                if (since < started) since = started;
                var query = $"*[System[Provider[@Name='User32'] and EventID=1074 and TimeCreated[@SystemTime >= '{since:o}']]]";

                // the type is in Windows' language, so compare it with Windows' own word for a restart
                var restart = new StringBuilder(64);
                NativeMethods.LoadString(NativeLibrary.Load("user32.dll"), NativeMethods.IDS_RESTART, restart, restart.Capacity);

                var timer = Stopwatch.StartNew();
                while (timer.Elapsed.TotalSeconds < 2)
                {
                    using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true });
                    using var record = reader.ReadEvent();
                    if (record != null)
                    {
                        var type = record.Properties[4].Value as string;
                        return type == "restart" || type == restart.ToString() ? SystemStateEvent.SystemRestart : SystemStateEvent.SystemShutdown;
                    }

                    Thread.Sleep(200);
                }
            }
            catch (Exception ex)
            {
                Log.Error("[SYSTEMSTATE] Error while checking for a restart: {err}", ex.Message);
            }

            return SystemStateEvent.SystemShutdown;
        }

        /// <summary>
        /// Process a session ending, with the sensors paused so they can't overwrite what we send
        /// </summary>
        /// <param name="flags">WM_QUERYENDSESSION's lParam</param>
        internal static void ProcessSessionEnd(long flags)
        {
            try
            {
                SensorsManager.Pause();

                // installers close us this way too, but then the session isn't ending
                var sessionEnding = NativeMethods.GetSystemMetrics(NativeMethods.SM_SHUTTINGDOWN) != 0;
                if ((flags & NativeMethods.ENDSESSION_CLOSEAPP) != 0 && !sessionEnding) Log.Information("[SYSTEMSTATE] Asked to close");
                else AnnounceHalt((flags & NativeMethods.ENDSESSION_LOGOFF) != 0 ? SystemStateEvent.Logoff : GetShutdownEvent());

                Task.Run(() => HelperFunctions.ShutdownAsync(TimeSpan.Zero));
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "[SYSTEMSTATE] Error while processing session end: {err}", ex.Message);
            }
        }

        /// <summary>
        /// Process suspending, resuming or a changed monitor powerstate
        /// </summary>
        /// <param name="m"></param>
        internal static void ProcessMonitorPowerChange(Message m)
        {
            try
            {
                if (m.WParam == (IntPtr)NativeMethods.PBT_APMSUSPEND) AnnounceHalt(SystemStateEvent.Suspend);
                if (m.WParam == (IntPtr)NativeMethods.PBT_APMRESUMEAUTOMATIC)
                {
                    Log.Information("[SYSTEMSTATE] Session resuming");
                    LastSystemStateEvent = SystemStateEvent.Resume;
                    SharedSystemStateManager.SetSystemStateEvent(SystemStateEvent.Resume, true);
                    Task.Run(() => Variables.MqttManager.AnnounceAvailabilityAsync());
                }

                if (m.WParam != (IntPtr)NativeMethods.PBT_POWERSETTINGCHANGE) return;

                var settings = (NativeMethods.POWERBROADCAST_SETTING)m.GetLParam(typeof(NativeMethods.POWERBROADCAST_SETTING))!;
                LastMonitorPowerEvent = settings.Data switch
                {
                    0 => MonitorPowerEvent.PowerOff,
                    1 => MonitorPowerEvent.PowerOn,
                    2 => MonitorPowerEvent.Dimmed,
                    _ => MonitorPowerEvent.Unknown
                };
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "[SYSTEMSTATE] Error while processing monitor power change: {err}", ex.Message);
            }
            finally
            {
                m.Result = (IntPtr)1;
            }
        }

        /// <summary>
        /// Hooks onto system events and acts accordingly
        /// </summary>
        private static void Monitor()
        {
            try
            {
                LastSystemStateChange = DateTime.Now;

                // bind all events
                SystemEvents.SessionSwitch += SystemEventsOnSessionSwitch;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "[SYSTEMSTATE] Error while processing change: {err}", ex.Message);
            }
        }

        private static void SystemEventsOnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            // something changed to the session (eg. local or remote login, logout, etc)
            switch (e.Reason)
            {
                case SessionSwitchReason.ConsoleConnect:
                    LastSystemStateEvent = SystemStateEvent.ConsoleConnect;
                    break;

                case SessionSwitchReason.ConsoleDisconnect:
                    LastSystemStateEvent = SystemStateEvent.ConsoleDisconnect;
                    break;

                case SessionSwitchReason.RemoteConnect:
                    LastSystemStateEvent = SystemStateEvent.RemoteConnect;
                    break;

                case SessionSwitchReason.RemoteDisconnect:
                    LastSystemStateEvent = SystemStateEvent.RemoteDisconnect;
                    break;

                case SessionSwitchReason.SessionLock:
                    LastSystemStateEvent = SystemStateEvent.SessionLock;
                    break;

                case SessionSwitchReason.SessionLogoff:
                    LastSystemStateEvent = SystemStateEvent.SessionLogoff;
                    break;

                case SessionSwitchReason.SessionLogon:
                    LastSystemStateEvent = SystemStateEvent.SessionLogon;
                    break;

                case SessionSwitchReason.SessionRemoteControl:
                    LastSystemStateEvent = SystemStateEvent.SessionRemoteControl;
                    break;

                case SessionSwitchReason.SessionUnlock:
                    LastSystemStateEvent = SystemStateEvent.SessionUnlock;
                    break;
            }
        }
    }
}
