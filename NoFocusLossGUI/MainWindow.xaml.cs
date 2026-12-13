using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using SharpestInjector;

namespace NoFocusLossGUI
{
    public partial class MainWindow : Window
    {
        public MainWindow()
        {
            InitializeComponent();

            Dll32 = PeFile.Parse("NoFocusLoss.dll");
            Dll64 = PeFile.Parse("NoFocusLoss64.dll");

            _muteTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _muteTimer.Tick += MuteTimer_Tick;
            _muteTimer.Start();

            this.Closing += MainWindow_Closing;
        }

        public List<ProcessInfo> ProcessBindTest = new List<ProcessInfo>();

        PeFile Dll32;
        PeFile Dll64;
        private readonly DispatcherTimer _muteTimer;
        private readonly Dictionary<int, bool> _lastMuteState = new Dictionary<int, bool>();

        private void Refresh(object sender, RoutedEventArgs e)
        {
            ProcessBindTest.Clear();
            Processes.Items.Clear();

            var injectedPids = new HashSet<int>();
            foreach (var item in InjectedProcesses.Items)
            {
                if (item is ProcessInfo injectedProc)
                    injectedPids.Add(GetProcessIdSafe(injectedProc));
            }

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var proc = Injector.GetProcessInfo(process);

                    if (proc.Modules.Count == 0 || proc.WindowHandle == IntPtr.Zero)
                        continue;

                    if (injectedPids.Contains(process.Id))
                        continue;

                    string fileName = Path.GetFileName(proc.Modules.First().Value.Path);
                    proc.FileName = fileName;

                    ProcessBindTest.Add(proc);
                }
                catch
                {
                }
            }

            ProcessBindTest = ProcessBindTest.OrderBy(x => x.ToString(), StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var proc in ProcessBindTest)
            {
                Processes.Items.Add(proc);
            }
        }

        private void Inject(object sender, RoutedEventArgs e)
        {
            var selected = Processes.SelectedItem as ProcessInfo;

            if (selected == null)
                return;

            PeFile dll = Dll64;

            if (selected.Is64Bit == false)
            {
                dll = Dll32;
            }

            Injector.Inject(selected, dll);

            Processes.Items.Remove(selected);
            InjectedProcesses.Items.Add(selected);
        }

        private void Unload(object sender, RoutedEventArgs e)
        {
            var selected = InjectedProcesses.SelectedItem as ProcessInfo;

            if (selected == null)
                return;

            PeFile dll = Dll64;

            if (selected.Is64Bit == false)
            {
                dll = Dll32;
            }

            Injector.Unload(selected, dll);

            int pid = GetProcessIdSafe(selected);
            if (pid > 0)
            {
                AudioMuter.SetProcessMute(pid, false);
                _lastMuteState.Remove(pid);
            }

            InjectedProcesses.Items.Remove(selected);
            Processes.Items.Add(selected);
        }

        private void MuteTimer_Tick(object sender, EventArgs e)
        {
            if (InjectedProcesses.Items.Count == 0)
                return;

            uint activePid = AudioMuter.GetForegroundProcessId();

            foreach (var item in InjectedProcesses.Items)
            {
                if (item is ProcessInfo proc)
                {
                    int pid = GetProcessIdSafe(proc);
                    if (pid <= 0)
                        continue;

                    bool shouldMute = (uint)pid != activePid;

                    if (!_lastMuteState.TryGetValue(pid, out bool prevMute) || prevMute != shouldMute)
                    {
                        AudioMuter.SetProcessMute(pid, shouldMute);
                        _lastMuteState[pid] = shouldMute;
                    }
                }
            }
        }

        private void MainWindow_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _muteTimer.Stop();
            foreach (var pid in _lastMuteState.Keys.ToList())
            {
                AudioMuter.SetProcessMute(pid, false);
            }
            _lastMuteState.Clear();
        }

        private static int GetProcessIdSafe(ProcessInfo proc)
        {
            try
            {
                var prop = proc.GetType().GetProperty("Id") ?? proc.GetType().GetProperty("ProcessId");
                if (prop != null)
                    return Convert.ToInt32(prop.GetValue(proc));

                var field = proc.GetType().GetField("Id") ?? proc.GetType().GetField("ProcessId");
                if (field != null)
                    return Convert.ToInt32(field.GetValue(proc));

                if (proc.WindowHandle != IntPtr.Zero)
                {
                    AudioMuter.GetWindowThreadProcessId(proc.WindowHandle, out uint pid);
                    return (int)pid;
                }
            }
            catch
            {
            }
            return 0;
        }
    }

    internal static class AudioMuter
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        public static uint GetForegroundProcessId()
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero)
                return 0;

            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid;
        }

        public static void SetProcessMute(int pid, bool mute)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioSessionManager2 mgr = null;
            IAudioSessionEnumerator sessionEnumerator = null;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                enumerator.GetDefaultAudioEndpoint(0, 1, out device);

                Guid iidSessionMgr = typeof(IAudioSessionManager2).GUID;
                device.Activate(ref iidSessionMgr, 0, IntPtr.Zero, out object objMgr);
                mgr = (IAudioSessionManager2)objMgr;

                mgr.GetSessionEnumerator(out sessionEnumerator);
                sessionEnumerator.GetCount(out int count);

                for (int i = 0; i < count; i++)
                {
                    sessionEnumerator.GetSession(i, out IAudioSessionControl ctl);
                    if (ctl != null)
                    {
                        try
                        {
                            if (ctl is IAudioSessionControl2 ctl2)
                            {
                                ctl2.GetProcessId(out uint sessionPid);
                                if (sessionPid == (uint)pid && ctl is ISimpleAudioVolume volume)
                                {
                                    Guid ctx = Guid.Empty;
                                    volume.SetMute(mute, ref ctx);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(ctl);
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                if (sessionEnumerator != null) Marshal.ReleaseComObject(sessionEnumerator);
                if (mgr != null) Marshal.ReleaseComObject(mgr);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int NotImpl1();
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int NotImpl1();
            int NotImpl2();
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int SessionCount);
            [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl { }

        [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int NotImpl1(); int NotImpl2(); int NotImpl3(); int NotImpl4(); int NotImpl5();
            int NotImpl6(); int NotImpl7(); int NotImpl8(); int NotImpl9();
            int NotImpl10(); int NotImpl11();
            [PreserveSig] int GetProcessId(out uint pRetVal);
        }

        [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float fLevel, ref Guid EventContext);
            [PreserveSig] int GetMasterVolume(out float pfLevel);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid EventContext);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }
    }
}
