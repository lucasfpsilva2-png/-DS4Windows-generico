// Suporte a controles Xbox (XInput) e genéricos (HID) como entrada. GPL-3.0, como o DS4Windows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace DS4Windows.InputDevices
{
    public class GenericDevice : DS4Device
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Pad { public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Vib { public ushort Left, Right; }
        [DllImport("xinput1_4.dll", EntryPoint = "#100")] // XInputGetStateEx: inclui o botão Guide
        private static extern uint XGet(int slot, out Pad pad);
        [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
        private static extern uint XSet(int slot, ref Vib vib);
        [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr data);
        [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort len, IntPtr data);
        [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value, IntPtr data, byte[] report, int len);
        [DllImport("hid.dll")] private static extern int HidP_GetUsages(int type, ushort page, ushort link, [Out] ushort[] usages, ref uint count, IntPtr data, byte[] report, int len);
        private const int OK = 0x00110000;

        // Slots XInput dos controles virtuais (nunca devem ser lidos, para não criar loop)
        public static readonly HashSet<int> VirtualSlots = new HashSet<int>();
        private static readonly HashSet<int> UsedSlots = new HashSet<int>();

        public override event ReportHandler<EventArgs> Report = null;
        public override event EventHandler<EventArgs> Removal = null;

        private Thread worker;
        private volatile bool stop;
        private int slot = -1;
        private bool isXInput;
        private readonly Dictionary<ushort, (long min, long max)> axes = new Dictionary<ushort, (long, long)>();

        public GenericDevice(HidDevice hidDevice, string disName, VidPidFeatureSet featureSet)
            : base(hidDevice, disName, featureSet) { }

        // Registra todo gamepad/joystick HID que o DS4Windows não conhece
        public static VidPidInfo[] AddUnknown(VidPidInfo[] known)
        {
            var list = known.ToList();
            foreach (HidDevice d in HidDevices.Enumerate())
            {
                var caps = d.Capabilities;
                int vid = d.Attributes.VendorId, pid = d.Attributes.ProductId;
                if (caps.UsagePage != 1 || (caps.Usage != 4 && caps.Usage != 5) ||
                    list.Any(k => k.vid == vid && k.pid == pid) || Global.CheckIfVirtualDevice(d.DevicePath))
                    continue;
                bool x = d.DevicePath.ToLower().Contains("ig_");
                list.Add(new VidPidInfo(vid, pid, x ? "Controle Xbox (XInput)" : "Controle generico",
                    InputDeviceType.Generic, VidPidFeatureSet.NoGyroCalib));
            }
            return list.ToArray();
        }

        public override void PostInit()
        {
            conType = ConnectionType.USB;
            Mac = hDevice.GenerateFakeHwSerial();
            deviceType = InputDeviceType.DS4; // reaproveita as opções e telas do DS4
            gyroMouseSensSettings = new GyroMouseSens();
            optionsStore = new DS4ControllerOptions(deviceType);
            synced = true;
            battery = 99;

            isXInput = hDevice.DevicePath.ToLower().Contains("ig_");
            if (!isXInput) return;
            lock (UsedSlots)
            {
                for (int i = 0; i < 4 && slot < 0; i++)
                    if (!VirtualSlots.Contains(i) && !UsedSlots.Contains(i) && XGet(i, out _) == 0)
                        UsedSlots.Add(slot = i);
            }
            if (slot < 0) exitOutputThread = true; // sem slot livre: ignora o dispositivo
        }

        public override void StartUpdate()
        {
            if (worker != null) return;
            stop = false;
            worker = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
            worker.Start();
        }

        public override void StopUpdate()
        {
            stop = true;
            if (!isXInput) hDevice.CancelIO();
            if (worker != null && worker != Thread.CurrentThread) worker.Join(500);
            if (slot >= 0)
            {
                var off = new Vib();
                XSet(slot, ref off);
                lock (UsedSlots) UsedSlots.Remove(slot);
            }
        }

        private void Loop()
        {
            IntPtr data = IntPtr.Zero;
            byte[] report = new byte[Math.Max(1, (int)hDevice.Capabilities.InputReportByteLength)];
            var clock = Stopwatch.StartNew();
            var lastVib = new Vib();
            Debouncer = SetupDebouncer();
            try
            {
                if (!isXInput) data = ReadCaps();
                while (!stop)
                {
                    if (isXInput)
                    {
                        Thread.Sleep(4);
                        if (XGet(slot, out Pad p) != 0) break;
                        FromXInput(p);
                        var rumble = testRumble.rumbleState;
                        var vib = new Vib
                        {
                            Left = (ushort)(rumble.RumbleMotorStrengthLeftHeavySlow * 257),
                            Right = (ushort)(rumble.RumbleMotorStrengthRightLightFast * 257)
                        };
                        if (vib.Left != lastVib.Left || vib.Right != lastVib.Right)
                        {
                            XSet(slot, ref vib);
                            lastVib = vib;
                        }
                    }
                    else
                    {
                        if (hDevice.ReadFile(report) != HidDevice.ReadStatus.Success) break;
                        FromHid(data, report);
                    }

                    double secs = clock.Elapsed.TotalSeconds;
                    clock.Restart();
                    Latency = secs * 1000.0;
                    cState.ReportTimeStamp = DateTime.UtcNow;
                    cState.elapsedTime = secs;
                    cState.totalMicroSec = pState.totalMicroSec + (ulong)(secs * 1000000);
                    Report?.Invoke(this, EventArgs.Empty);
                    cState.CopyTo(pState);

                    if (hasInputEvts) // ações enfileiradas pelo programa (troca de perfil etc.)
                    {
                        lock (eventQueueLock)
                        {
                            while (eventQueue.Count > 0) eventQueue.Dequeue().Invoke();
                            hasInputEvts = false;
                        }
                    }
                }
            }
            finally
            {
                if (data != IntPtr.Zero) HidD_FreePreparsedData(data);
            }

            if (!stop) // controle desconectado
            {
                if (slot >= 0) lock (UsedSlots) UsedSlots.Remove(slot);
                isRemoved = true;
                Removal?.Invoke(this, EventArgs.Empty);
            }
        }

        private void FromXInput(Pad p)
        {
            bool B(int mask) => (p.Buttons & mask) != 0;
            cState.DpadUp = B(0x1); cState.DpadDown = B(0x2); cState.DpadLeft = B(0x4); cState.DpadRight = B(0x8);
            cState.Options = B(0x10); cState.Share = B(0x20); cState.L3 = B(0x40); cState.R3 = B(0x80);
            cState.L1 = B(0x100); cState.R1 = B(0x200); cState.PS = B(0x400);
            cState.Cross = B(0x1000); cState.Circle = B(0x2000); cState.Square = B(0x4000); cState.Triangle = B(0x8000);
            cState.L2 = cState.L2Raw = p.LT; cState.R2 = cState.R2Raw = p.RT;
            cState.L2Btn = p.LT > 0; cState.R2Btn = p.RT > 0;
            cState.LX = Stick(p.LX); cState.LY = (byte)(255 - Stick(p.LY));
            cState.RX = Stick(p.RX); cState.RY = (byte)(255 - Stick(p.RY));
        }

        private static byte Stick(short v) => (byte)((v + 32768) >> 8);

        private IntPtr ReadCaps()
        {
            if (!HidD_GetPreparsedData(hDevice.SafeReadHandle.DangerousGetHandle(), out IntPtr data))
                return IntPtr.Zero;
            const int size = 72; // sizeof(HIDP_VALUE_CAPS)
            ushort len = 64;
            byte[] c = new byte[size * len];
            if (HidP_GetValueCaps(0, c, ref len, data) != OK) return data;
            for (int i = 0; i < len; i++)
            {
                int o = i * size;
                if (BitConverter.ToUInt16(c, o) != 1) continue;
                int bits = BitConverter.ToUInt16(c, o + 18);
                long min = BitConverter.ToInt32(c, o + 40), max = BitConverter.ToInt32(c, o + 44);
                if (max <= min) { min = 0; max = (1L << Math.Min(bits, 32)) - 1; }
                int first = BitConverter.ToUInt16(c, o + 56);
                int last = c[o + 12] != 0 ? BitConverter.ToUInt16(c, o + 58) : first;
                for (int u = first; u <= last; u++) axes[(ushort)u] = (min, max);
            }
            return data;
        }

        private double? Axis(IntPtr data, byte[] r, ushort usage)
        {
            if (!axes.TryGetValue(usage, out var a) ||
                HidP_GetUsageValue(0, 1, 0, usage, out uint v, data, r, r.Length) != OK) return null;
            return Math.Clamp((v - a.min) / (double)(a.max - a.min), 0.0, 1.0);
        }

        // Layout comum de controles DirectInput. Botões trocados podem ser remapeados no perfil.
        private void FromHid(IntPtr data, byte[] r)
        {
            ushort[] list = new ushort[64];
            uint n = 64;
            if (HidP_GetUsages(0, 9, 0, list, ref n, data, r, r.Length) != OK) n = 0;
            bool B(int b) => Array.IndexOf(list, (ushort)b, 0, (int)n) >= 0;
            cState.Triangle = B(1); cState.Circle = B(2); cState.Cross = B(3); cState.Square = B(4);
            cState.L1 = B(5); cState.R1 = B(6);
            cState.Share = B(9); cState.Options = B(10); cState.L3 = B(11); cState.R3 = B(12); cState.PS = B(13);

            // Analógico direito em Z/Rz; se o controle não tiver, usa Rx/Ry
            bool zr = axes.ContainsKey(0x32) && axes.ContainsKey(0x35);
            byte Val(ushort u) => Axis(data, r, u) is double d ? (byte)Math.Round(d * 255) : (byte)128;
            cState.LX = Val(0x30); cState.LY = Val(0x31);
            cState.RX = Val((ushort)(zr ? 0x32 : 0x33)); cState.RY = Val((ushort)(zr ? 0x35 : 0x34));
            // Gatilhos digitais (botões 7 e 8)
            cState.L2Btn = B(7); cState.R2Btn = B(8);
            cState.L2 = cState.L2Raw = (byte)(B(7) ? 255 : 0);
            cState.R2 = cState.R2Raw = (byte)(B(8) ? 255 : 0);

            // Direcional (hat): 8 posições no sentido horário a partir de cima
            int h = -1;
            if (axes.TryGetValue(0x39, out var a) &&
                HidP_GetUsageValue(0, 1, 0, 0x39, out uint hv, data, r, r.Length) == OK &&
                hv >= a.min && hv <= a.max)
                h = (int)(hv - a.min);
            cState.DpadUp = h == 7 || h == 0 || h == 1;
            cState.DpadRight = h >= 1 && h <= 3;
            cState.DpadDown = h >= 3 && h <= 5;
            cState.DpadLeft = h >= 5 && h <= 7;
        }
    }
}
