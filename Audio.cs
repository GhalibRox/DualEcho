// DualEcho - plays whatever the PC is playing on several speakers at once. Every speaker is timed
// against its own device clock, so the speakers stay locked together to a fraction of a millisecond.
// Builds with the C# compiler that ships with Windows (see build.ps1). No dependencies.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace DualEcho
{
    // ---------------------------------------------------------------- WASAPI interop

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection devices);
        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(uint access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    // The device's own account of how much of a stream it has played, stamped with the PC clock.
    [ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClock
    {
        void GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, out ulong qpcPosition);
        void GetCharacteristics(out uint characteristics);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr p;
    }

    static class Native
    {
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] public static extern uint timeEndPeriod(uint ms);
        [DllImport("ole32.dll")] public static extern int PropVariantClear(ref PROPVARIANT pv);
        [DllImport("avrt.dll", CharSet = CharSet.Unicode)] static extern IntPtr AvSetMmThreadCharacteristics(string task, ref uint index);
        [DllImport("avrt.dll")] static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        public const uint CLSCTX_ALL = 23;
        public const uint DEVICE_STATE_ACTIVE = 1;
        public const uint FLAG_LOOPBACK = 0x00020000;
        public const uint FLAG_AUTOCONVERT = 0x80000000 | 0x08000000; // AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
        public const uint BUFFER_SILENT = 2;

        public static Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        public static Guid IID_IAudioRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
        public static Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        public static Guid IID_IAudioClock = new Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7");

        public static void Release(object o)
        {
            if (o != null) { try { Marshal.ReleaseComObject(o); } catch { } }
        }

        // The PC clock, in the 100-nanosecond units Windows stamps audio with.
        public static double Now() { return (double)Stopwatch.GetTimestamp() * 1e7 / Stopwatch.Frequency; }

        // Has Windows schedule the calling thread as real-time audio, so other programs can't make it stutter.
        public static IntPtr AudioPriority()
        {
            try { uint index = 0; return AvSetMmThreadCharacteristics("Pro Audio", ref index); }
            catch { return IntPtr.Zero; }
        }

        public static void EndAudioPriority(IntPtr handle)
        {
            if (handle == IntPtr.Zero) return;
            try { AvRevertMmThreadCharacteristics(handle); } catch { }
        }
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float levelDb, ref Guid context);
        void SetMasterVolumeLevelScalar(float level, ref Guid context);
        void GetMasterVolumeLevel(out float levelDb);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        void GetChannelVolumeLevel(uint channel, out float levelDb);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        void GetVolumeStepInfo(out uint step, out uint stepCount);
        void VolumeStepUp(ref Guid context);
        void VolumeStepDown(ref Guid context);
        void QueryHardwareSupport(out uint mask);
        void GetVolumeRange(out float minDb, out float maxDb, out float stepDb);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }

    // How loud a device is playing right now, without opening a stream on it.
    class DeviceMeter
    {
        IAudioMeterInformation meter;

        public DeviceMeter(string deviceId)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            try
            {
                en = Devices.NewEnumerator();
                en.GetDevice(deviceId, out dev);
                Guid iid = new Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064");
                object o;
                dev.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out o);
                meter = (IAudioMeterInformation)o;
            }
            catch { meter = null; }
            finally { Native.Release(dev); Native.Release(en); }
        }

        public float Peak()
        {
            try { float v; meter.GetPeakValue(out v); return v; }
            catch { return 0; }
        }
    }

    static class Probe
    {
        // Loopback-captures a device for a while; returns frames received and the loudest sample.
        public static string Loopback(string deviceId, double seconds)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object clientObj = null, captureObj = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                en = Devices.NewEnumerator();
                en.GetDevice(deviceId, out dev);
                dev.Activate(ref Native.IID_IAudioClient, Native.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                IAudioClient client = (IAudioClient)clientObj;
                client.GetMixFormat(out mix);
                int tag = (ushort)Marshal.ReadInt16(mix, 0);
                int channels = Marshal.ReadInt16(mix, 2);
                int rate = Marshal.ReadInt32(mix, 4);
                int bits = Marshal.ReadInt16(mix, 14);
                if (tag == 0xFFFE) tag = Marshal.ReadInt32(mix, 24);
                client.Initialize(0, Native.FLAG_LOOPBACK, 2000000, 0, mix, IntPtr.Zero);
                client.GetService(ref Native.IID_IAudioCaptureClient, out captureObj);
                IAudioCaptureClient capture = (IAudioCaptureClient)captureObj;
                long frames = 0, silent = 0;
                float peak = 0;
                float[] buf = new float[0];
                Stopwatch sw = Stopwatch.StartNew();
                client.Start();
                while (sw.Elapsed.TotalSeconds < seconds)
                {
                    Thread.Sleep(10);
                    uint next;
                    capture.GetNextPacketSize(out next);
                    while (next > 0)
                    {
                        IntPtr data; uint n, flags; ulong p1, p2;
                        capture.GetBuffer(out data, out n, out flags, out p1, out p2);
                        frames += n;
                        if ((flags & Native.BUFFER_SILENT) != 0) silent += n;
                        else if (tag == 3 && bits == 32)
                        {
                            int count = (int)n * channels;
                            if (buf.Length < count) buf = new float[count];
                            Marshal.Copy(data, buf, 0, count);
                            for (int i = 0; i < count; i++) { float v = Math.Abs(buf[i]); if (v > peak) peak = v; }
                        }
                        capture.ReleaseBuffer(n);
                        capture.GetNextPacketSize(out next);
                    }
                }
                client.Stop();
                return "format tag " + tag + " " + bits + "bit " + channels + "ch " + rate + "Hz, frames " + frames + " (silent-flagged " + silent + "), peak " + peak.ToString("0.0000");
            }
            catch (Exception ex) { return "FAILED " + ex.Message.Trim(); }
            finally
            {
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                Native.Release(captureObj);
                Native.Release(clientObj);
                Native.Release(dev);
                Native.Release(en);
            }
        }
    }

    // The speaker's own volume, as Windows sees it (for Bluetooth this is the volume on the speaker itself).
    class DeviceVolume
    {
        IAudioEndpointVolume vol;

        public DeviceVolume(string deviceId)
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            try
            {
                en = Devices.NewEnumerator();
                en.GetDevice(deviceId, out dev);
                Guid iid = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
                object o;
                dev.Activate(ref iid, Native.CLSCTX_ALL, IntPtr.Zero, out o);
                vol = (IAudioEndpointVolume)o;
            }
            catch { vol = null; }
            finally { Native.Release(dev); Native.Release(en); }
        }

        public bool Ok { get { return vol != null; } }

        public double Get()
        {
            try { float v; vol.GetMasterVolumeLevelScalar(out v); return v * 100.0; }
            catch { return -1; }
        }

        public void Set(double percent)
        {
            try { Guid ctx = Guid.Empty; vol.SetMasterVolumeLevelScalar((float)(percent / 100.0), ref ctx); }
            catch { }
        }

        public bool GetMute()
        {
            try { bool m; vol.GetMute(out m); return m; }
            catch { return false; }
        }

        public void SetMute(bool mute)
        {
            try { Guid ctx = Guid.Empty; vol.SetMute(mute, ref ctx); }
            catch { }
        }
    }

    // ---------------------------------------------------------------- measuring with a microphone

    // The test sound: a 40 ms sweep between 1 and 6 kHz. Unlike a beep, the moment it arrives can be
    // pinned down to a few hundredths of a millisecond, and a rising sweep can't be mistaken for a falling one.
    static class Sweep
    {
        public const double Low = 1000, High = 6000, Seconds = 0.040;

        public static double At(double t, bool quadrature, bool down)
        {
            if (t < 0 || t >= Seconds) return 0;
            double env = 0.5 - 0.5 * Math.Cos(2 * Math.PI * t / Seconds);
            double k = (High - Low) / Seconds;
            double ph = down ? 2 * Math.PI * (High * t - 0.5 * k * t * t) : 2 * Math.PI * (Low * t + 0.5 * k * t * t);
            return env * (quadrature ? Math.Cos(ph) : Math.Sin(ph));
        }

        // For every moment of a recording: how strongly a rising sweep, and a falling sweep, starts there.
        // The results are at a reduced sample rate (rate / dec).
        public static void Match(float[] x, int count, int rate, out double[] up, out double[] down, out int dec)
        {
            dec = Math.Max(1, rate / 22050);
            int drate = rate / dec, n = count / dec;
            float[] y = new float[n];
            for (int i = 0; i < n; i++)
            {
                float s = 0;
                for (int k = 0; k < dec; k++) s += x[i * dec + k];
                y[i] = s / dec;
            }
            int len = (int)(Seconds * drate);
            float[] uc = new float[len], us = new float[len], dc = new float[len], ds = new float[len];
            for (int j = 0; j < len; j++)
            {
                double t = (double)j / drate;
                uc[j] = (float)At(t, true, false);
                us[j] = (float)At(t, false, false);
                dc[j] = (float)At(t, true, true);
                ds[j] = (float)At(t, false, true);
            }
            int m = Math.Max(0, n - len);
            up = new double[m];
            down = new double[m];
            for (int i = 0; i < m; i++)
            {
                float a = 0, b = 0, c = 0, d = 0;
                for (int j = 0; j < len; j++)
                {
                    float v = y[i + j];
                    a += v * uc[j]; b += v * us[j]; c += v * dc[j]; d += v * ds[j];
                }
                up[i] = Math.Sqrt((double)a * a + (double)b * b);
                down[i] = Math.Sqrt((double)c * c + (double)d * d);
            }
        }

        // Where `count` sweeps, `every` seconds apart, begin in `env` (fractional positions), or null when
        // they are not all clearly there. `other` is the detector for the opposite sweep: whatever it sees
        // far more strongly nearby belongs to the other speaker and is ignored.
        public static double[] Arrivals(double[] env, double[] other, int rate, int count, double every, out double quality)
        {
            quality = 0;
            int n = env.Length;
            if (n < rate / 4) return null;
            int block = Math.Max(1, rate / 200);
            int blocks = n / block + 1;
            double[] loud = new double[blocks];
            for (int i = 0; i < n; i++) { int j = i / block; if (other[i] > loud[j]) loud[j] = other[i]; }
            double[] work = new double[n];
            for (int j = 0; j < blocks; j++)
            {
                double near = 0;
                for (int k = Math.Max(0, j - 9); k <= Math.Min(blocks - 1, j + 9); k++) if (loud[k] > near) near = loud[k];
                int end = Math.Min(n, (j + 1) * block);
                for (int i = j * block; i < end; i++) work[i] = env[i] >= 0.2 * near ? env[i] : 0;
            }

            double[] sorted = (double[])env.Clone();
            Array.Sort(sorted);
            double floor = sorted[n / 2];

            int guard = (int)(0.4 * every * rate);
            int[] peaks = new int[count];
            double weakest = double.MaxValue;
            for (int e = 0; e < count; e++)
            {
                int best = 0;
                for (int i = 1; i < n; i++) if (work[i] > work[best]) best = i;
                if (work[best] <= 0) return null;
                if (work[best] < weakest) weakest = work[best];
                peaks[e] = best;
                int from = Math.Max(0, best - guard), to = Math.Min(n, best + guard);
                for (int i = from; i < to; i++) work[i] = 0;
            }
            Array.Sort(peaks);
            quality = floor > 0 ? weakest / floor : 9999;

            // The loudest arrival can be an echo off a wall; the sound that came straight from the speaker
            // is the first strong one, up to 12 ms earlier. Judge that on all the sweeps together, so that
            // every sweep is read at the same point.
            int back = rate * 12 / 1000;
            double[] shape = new double[back + 2];
            for (int e = 0; e < count; e++)
                for (int j = 0; j < back + 2; j++)
                {
                    int i = peaks[e] - back + j;
                    if (i >= 0 && i < n) shape[j] += env[i];
                }
            int lead = 0;
            for (int j = back - 1; j >= 1; j--)
                if (shape[j] >= 0.45 * shape[back] && shape[j] >= shape[j - 1] && shape[j] >= shape[j + 1]) lead = back - j;

            double[] result = new double[count];
            for (int e = 0; e < count; e++)
            {
                int p = Math.Max(1, peaks[e] - lead);
                if (lead > 0)
                    for (int i = Math.Max(1, p - 2); i <= Math.Min(n - 2, p + 2); i++) if (env[i] > env[p]) p = i;
                double d = 0;
                if (p > 0 && p < n - 1)
                {
                    double a = env[p - 1], b = env[p], c = env[p + 1];
                    double den = a - 2 * b + c;
                    if (den != 0) d = 0.5 * (a - c) / den;
                    if (d > 1) d = 1; else if (d < -1) d = -1;
                }
                result[e] = p + d;
            }
            // They must be exactly as far apart as they were played.
            for (int e = 1; e < count; e++)
                if (Math.Abs((result[e] - result[0]) - e * every * rate) > 0.0015 * rate) return null;
            return result;
        }
    }

    // Records one microphone, keeping the PC-clock stamp of every packet so a sound can be timed exactly.
    class MicTap
    {
        public string Id, Name, Error;
        public bool Loopback;            // record what a speaker is being sent instead of a microphone
        public int Rate;
        public float[] Data;
        public volatile int Count;
        readonly List<int> pktIndex = new List<int>();
        readonly List<double> pktTime = new List<double>();
        readonly double seconds;
        volatile bool stop;
        Thread thread;
        double q0, fa, fb;

        public MicTap(string id, string name, double seconds)
        {
            Id = id;
            Name = name;
            this.seconds = seconds;
        }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
        }

        public void Stop() { stop = true; if (thread != null) thread.Join(3000); }

        void Run()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object clientObj = null, captureObj = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                en = Devices.NewEnumerator();
                en.GetDevice(Id, out dev);
                dev.Activate(ref Native.IID_IAudioClient, Native.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                IAudioClient client = (IAudioClient)clientObj;
                client.GetMixFormat(out mix);
                int tag = (ushort)Marshal.ReadInt16(mix, 0);
                int channels = Marshal.ReadInt16(mix, 2);
                int rate = Marshal.ReadInt32(mix, 4);
                int bits = Marshal.ReadInt16(mix, 14);
                if (tag == 0xFFFE) tag = Marshal.ReadInt32(mix, 24);
                bool isFloat = tag == 3 && bits == 32;
                bool isInt16 = tag == 1 && bits == 16;
                if (!isFloat && !isInt16) throw new Exception("unsupported microphone format");
                client.Initialize(0, Loopback ? Native.FLAG_LOOPBACK : 0, 10000000, 0, mix, IntPtr.Zero);
                client.GetService(ref Native.IID_IAudioCaptureClient, out captureObj);
                IAudioCaptureClient capture = (IAudioCaptureClient)captureObj;

                int cap = (int)(seconds * rate);
                float[] data = new float[cap];
                float[] fbuf = new float[0];
                short[] sbuf = new short[0];
                Data = data;
                Rate = rate;
                client.Start();
                int got = 0;
                while (!stop && got < cap)
                {
                    Thread.Sleep(4);
                    uint next;
                    capture.GetNextPacketSize(out next);
                    while (next > 0)
                    {
                        IntPtr p; uint frames, flags; ulong p1, p2;
                        capture.GetBuffer(out p, out frames, out flags, out p1, out p2);
                        int n = (int)frames, total = n * channels;
                        if (fbuf.Length < total) fbuf = new float[total];
                        if ((flags & Native.BUFFER_SILENT) != 0) Array.Clear(fbuf, 0, total);
                        else if (isFloat) Marshal.Copy(p, fbuf, 0, total);
                        else
                        {
                            if (sbuf.Length < total) sbuf = new short[total];
                            Marshal.Copy(p, sbuf, 0, total);
                            for (int i = 0; i < total; i++) fbuf[i] = sbuf[i] / 32768f;
                        }
                        capture.ReleaseBuffer(frames);
                        lock (pktIndex)
                        {
                            pktIndex.Add(got);
                            pktTime.Add(p2 != 0 ? (double)p2 : Native.Now() - n * 1e7 / rate);
                        }
                        for (int i = 0; i < n && got < cap; i++)
                        {
                            float s = 0;
                            for (int c = 0; c < channels; c++) s += fbuf[i * channels + c];
                            data[got++] = s / channels;
                        }
                        Count = got;
                        capture.GetNextPacketSize(out next);
                    }
                }
                try { client.Stop(); } catch { }
            }
            catch (Exception ex) { Error = ex.Message.Trim(); }
            finally
            {
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                Native.Release(captureObj);
                Native.Release(clientObj);
                Native.Release(dev);
                Native.Release(en);
            }
        }

        // A straight line through the packet stamps: when (on the PC clock) each recorded sample was heard.
        public bool Fit()
        {
            lock (pktIndex)
            {
                int n = pktIndex.Count, skip = Math.Min(5, n / 4);
                int m = n - skip;
                if (m < 8) return false;
                q0 = pktTime[skip];
                double sx = 0, sy = 0, sxx = 0, sxy = 0;
                for (int i = skip; i < n; i++)
                {
                    double x = pktIndex[i], y = pktTime[i] - q0;
                    sx += x; sy += y; sxx += x * x; sxy += x * y;
                }
                double den = m * sxx - sx * sx;
                if (den == 0) return false;
                fb = (m * sxy - sx * sy) / den;
                fa = (sy - fb * sx) / m;
                // A microphone whose clock is wildly off its nominal rate is not telling the truth.
                return Math.Abs(fb / (1e7 / Rate) - 1) < 0.01;
            }
        }

        public double TimeOf(double index) { return q0 + fa + fb * index; }
    }

    class SyncReading
    {
        public double LateMs;            // how much later speaker B is heard than speaker A
        public double LagA, LagB;        // from "the PC played it" to "the microphone heard it", each speaker's own delay included
        public double SpreadA, SpreadB;  // how much the individual sweeps disagreed
        public double Quality;
        public string Mic;
        public string Detail = "";
    }

    // Auto-sync: every speaker plays a handful of quiet sweeps at exactly known moments while the
    // microphones listen; the gap between "played" and "heard" is that speaker's true lag.
    static class Calibrator
    {
        public const string Unheard = "The microphone couldn't hear both speakers clearly. Turn them up a little, keep the room quiet and try again.";
        // Heard well enough, but the chirps didn't arrive evenly: a speaker that has only just started is still
        // finding its feet (or something made a noise). Worth another go in a few seconds, no louder.
        public const string Unsteady = "The speakers hadn't settled yet. Try again in a few seconds.";
        public const int Sweeps = 5;
        const double Every = 0.11;       // seconds between one speaker's sweeps
        const double Gap = 0.20;         // pause between the first speaker's sweeps and the second's
        const int SettleMs = Output.SettlingMs + 700;   // a speaker that has just started isn't steady enough to measure

        static bool Skip(string name, bool isDefault)
        {
            string n = name.ToLowerInvariant();
            // Not real microphones.
            if (n.Contains("steam streaming") || n.Contains("stereo mix") || n.Contains("what u hear") || n.Contains("cable output") || n.Contains("voicemeeter")) return true;
            // Opening an Echo's own hands-free microphone would kick it out of music mode.
            if (n.Contains("echo")) return true;
            // Other Bluetooth hands-free microphones do the same to their headset; only use one if it is the chosen microphone.
            bool handsFree = n.Contains("hands-free") || n.Contains("hands free") || n.Contains("handsfree") || n.Contains("bluetooth") || n.Contains("airpods");
            return handsFree && !isDefault;
        }

        public const string Interrupted = "The sound came back before the check had finished.";

        public static string Measure(Engine e, Output a, Output b, float amp, double lagHintMs, out SyncReading reading)
        {
            return Measure(e, a, b, amp, lagHintMs, false, out reading);
        }

        // lagHintMs: roughly how long sound takes to come out (0 = unknown); only used to stop listening sooner.
        // onlyInSilence: for the check that runs in a pause - it gives way the moment the PC plays something again.
        public static string Measure(Engine e, Output a, Output b, float amp, double lagHintMs, bool onlyInSilence, out SyncReading reading)
        {
            reading = null;
            for (int i = 0; ; i++)
            {
                if (!e.Running) return "Stopped.";
                if (a.ReadyMs >= SettleMs && b.ReadyMs >= SettleMs) break;
                if (i > 150) return "One of the speakers isn't connected yet.";
                Thread.Sleep(100);
            }
            if (onlyInSilence && e.SecondsSinceSignal() < 1) return Interrupted;
            bool cut = false;
            int rate = e.SampleRate;
            if (rate <= 0) return "Stopped.";
            long every = (long)(Every * rate);
            double ownA = e.CommonMs + a.DelayMs, ownB = e.CommonMs + b.DelayMs;
            double tailMs = lagHintMs > 0 ? lagHintMs + 250 : Math.Max(ownA, ownB) + 800;
            double playMs = 250 + ((2 * Sweeps - 1) * Every + Gap + Sweep.Seconds) * 1000 + tailMs;

            List<MicTap> mics = new List<MicTap>();
            try
            {
                string def;
                foreach (DeviceInfo d in Devices.List(1, out def))
                    if (!Skip(d.Name, d.Id == def)) mics.Add(new MicTap(d.Id, d.Name, playMs / 1000 + 3));
            }
            catch { }
            if (mics.Count == 0) return "No microphone found - plug one in to use Auto-sync, or set the delay by ear.";

            int genA = a.Generation, genB = b.Generation;
            int bumps = a.Jumps + a.Underruns + b.Jumps + b.Underruns;
            TestPlan pa = new TestPlan(), pb = new TestPlan();
            try
            {
                foreach (MicTap m in mics) m.Start();
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 1500)
                {
                    bool any = false;
                    foreach (MicTap m in mics) if (m.Rate > 0 && m.Count > m.Rate / 10) any = true;
                    if (any) break;
                    Thread.Sleep(20);
                }
                e.Duck = true;                 // the programme steps aside while the sweeps play
                Thread.Sleep(150);
                pa.Start = (long)e.IndexAt(Native.Now() + 0.25e7);
                pa.Every = every;
                pa.Count = Sweeps;
                pa.Amp = amp;
                pb.Start = pa.Start + Sweeps * every + (long)(Gap * rate);
                pb.Every = every;
                pb.Count = Sweeps;
                pb.Amp = amp;
                pb.Down = true;
                a.Plan = pa;
                b.Plan = pb;
                sw.Restart();
                while (sw.ElapsedMilliseconds < playMs && e.Running)
                {
                    if (onlyInSilence && e.SecondsSinceSignal() < 0.3) { cut = true; break; }
                    Thread.Sleep(20);
                }
            }
            finally
            {
                a.Plan = null;
                b.Plan = null;
                e.Duck = false;
                foreach (MicTap m in mics) m.Stop();
            }
            if (!e.Running) return "Stopped.";
            if (cut) return Interrupted;
            if (a.Generation != genA || b.Generation != genB) return "A speaker reconnected in the middle of the measurement.";
            // A speaker that had to be re-timed while the chirps were playing spoils the reading for every microphone.
            bool retimed = a.Jumps + a.Underruns + b.Jumps + b.Underruns != bumps, unsteady = false;

            SyncReading best = null;
            string notes = retimed ? " [a speaker was re-timed during the chirps]" : "";
            foreach (MicTap m in mics)
            {
                if (m.Error != null) { notes += " [" + m.Name + ": " + m.Error + "]"; continue; }
                if (m.Data == null || m.Count < m.Rate || !m.Fit()) { notes += " [" + m.Name + ": no sound]"; continue; }
                double[] up, down;
                int dec;
                Sweep.Match(m.Data, m.Count, m.Rate, out up, out down, out dec);
                int drate = m.Rate / dec;
                double qa, qb;
                double[] ta = Sweep.Arrivals(up, down, drate, Sweeps, Every, out qa);
                double[] tb = Sweep.Arrivals(down, up, drate, Sweeps, Every, out qb);
                if (qa < 12 || qb < 12)
                {
                    notes += " [" + m.Name + ": unclear x" + qa.ToString("0") + "/x" + qb.ToString("0") + "]";
                    continue;
                }
                if (ta == null || tb == null)
                {
                    // Loud and clear, but not evenly spaced.
                    notes += " [" + m.Name + ": uneven x" + qa.ToString("0") + "/x" + qb.ToString("0") + "]";
                    unsteady = true;
                    continue;
                }
                double[] la = new double[Sweeps], lb = new double[Sweeps];
                for (int k = 0; k < Sweeps; k++)
                {
                    la[k] = (m.TimeOf(ta[k] * dec + (dec - 1) / 2.0) - e.TimeAt(pa.Start + k * every)) / 1e4;
                    lb[k] = (m.TimeOf(tb[k] * dec + (dec - 1) / 2.0) - e.TimeAt(pb.Start + k * every)) / 1e4;
                }
                SyncReading r = new SyncReading();
                double trendA, trendB;
                r.LagA = Middle(la, out r.SpreadA, out trendA);
                r.LagB = Middle(lb, out r.SpreadB, out trendB);
                r.LateMs = r.LagB - r.LagA;
                r.Quality = Math.Min(qa, qb);
                r.Mic = m.Name;
                string line = " [" + m.Name + ": A " + r.LagA.ToString("0.00") + " ms ±" + r.SpreadA.ToString("0.00") + " x" + qa.ToString("0") +
                    ", B " + r.LagB.ToString("0.00") + " ms ±" + r.SpreadB.ToString("0.00") + " x" + qb.ToString("0") + "]";
                notes += line;
                // Sound can't arrive before it is played, and a microphone whose readings wobble is no use.
                if (r.LagA < ownA - 5 || r.LagB < ownB - 5) continue;
                if (r.SpreadA > 0.6 || r.SpreadB > 0.6) { unsteady = true; continue; }
                // A lag that is still moving while it is being measured belongs to a speaker that hasn't settled.
                if (Math.Abs(trendA) > 0.2 || Math.Abs(trendB) > 0.2)
                {
                    notes += " [moving: " + trendA.ToString("0.00") + " / " + trendB.ToString("0.00") + " ms]";
                    unsteady = true;
                    continue;
                }
                // A microphone that passes through software before it reaches us hears everything late;
                // the one that hears it first is the most direct.
                if (best == null || r.LagA + r.LagB < best.LagA + best.LagB) best = r;
            }
            // One microphone with a clean, steady reading is enough, whatever the others made of it.
            if (best == null || retimed)
            {
                reading = new SyncReading();
                reading.Detail = notes.Trim();
                return retimed || unsteady ? Unsteady : Unheard;
            }
            best.Detail = notes.Trim();
            reading = best;
            return null;
        }

        // The middle one of the readings. One stray reading (a noise in the room) is left out of the rest:
        // spread = how far the others lie from the middle, trend = how much they moved from first to last.
        static double Middle(double[] values, out double spread, out double trend)
        {
            int n = values.Length;
            double[] s = (double[])values.Clone();
            Array.Sort(s);
            double mid = s[n / 2];
            int stray = 0;
            for (int k = 1; k < n; k++) if (Math.Abs(values[k] - mid) > Math.Abs(values[stray] - mid)) stray = k;
            spread = 0;
            double sk = 0, sv = 0, skk = 0, skv = 0;
            for (int k = 0; k < n; k++)
            {
                if (k == stray) continue;
                spread = Math.Max(spread, Math.Abs(values[k] - mid));
                sk += k; sv += values[k]; skk += (double)k * k; skv += k * values[k];
            }
            int used = n - 1;
            double den = used * skk - sk * sk;
            trend = den == 0 ? 0 : (used * skv - sk * sv) / den * (n - 1);
            return mid;
        }
    }

    // Developer aid: is what reaches each speaker an exact, unbroken copy of the source, and exactly as late
    // as it should be? Plays a quiet chord on the PC and compares what Windows is sending each speaker
    // (recorded digitally, no microphone) with what the source played.
    static class SelfTest
    {
        const double Clock = 12000;     // everything is compared at this rate

        public static void Integrity(Engine e, System.Text.StringBuilder log)
        {
            for (int i = 0; i < 150; i++)
            {
                bool ready = e.ActiveSourceId != null;
                foreach (Output o in e.Outputs) if (o.ReadyMs < 3500) ready = false;
                if (ready) break;
                Thread.Sleep(100);
            }
            MicTap source = new MicTap(e.ActiveSourceId, "source", 8);
            source.Loopback = true;
            List<MicTap> taps = new List<MicTap>();
            foreach (Output o in e.Outputs)
            {
                MicTap t = new MicTap(o.Id, o.Name, 8);
                t.Loopback = true;
                taps.Add(t);
            }
            using (System.Media.SoundPlayer player = new System.Media.SoundPlayer(new System.IO.MemoryStream(Chord(48000, 10))))
            {
                player.Play();
                Thread.Sleep(1500);
                source.Start();
                foreach (MicTap t in taps) t.Start();
                Thread.Sleep(6500);
                source.Stop();
                foreach (MicTap t in taps) t.Stop();
                player.Stop();
            }
            log.AppendLine("engine: base " + e.BaseMs + " ms, late packets " + e.LateEvents + ", " + e.CaptureStatus);
            if (source.Error != null || source.Count < source.Rate * 5 || !source.Fit()) { log.AppendLine("source: nothing recorded " + source.Error); return; }

            log.AppendLine("source: " + source.Rate + " Hz");
            double t0 = source.TimeOf(0) + 1.0e7;
            foreach (MicTap t in taps) if (t.Error != null || t.Count < t.Rate * 5 || !t.Fit()) { log.AppendLine(t.Name + ": nothing recorded " + t.Error); return; }
            for (int s = 0; s < taps.Count; s++)
            {
                Output o = e.Outputs[s];
                log.AppendLine(o.Name + " (" + taps[s].Rate + " Hz) against the source: " + Compare(source, taps[s], t0) +
                    "; should be about " + (e.CommonMs + o.DelayMs).ToString("0.00") + " ms; jumps " + o.Jumps + ", stumbles " + o.Underruns);
            }
            // The two speakers against each other: this is what staying in step means.
            if (taps.Count == 2)
                log.AppendLine(e.Outputs[1].Name + " against " + e.Outputs[0].Name + ": " + Compare(taps[0], taps[1], t0 + 0.5e7) +
                    "; delays say " + (e.Outputs[1].DelayMs - e.Outputs[0].DelayMs).ToString("0.000") + " ms");
        }

        // How much later `b` carries the same sound as `a`, how far that wanders from moment to moment, and
        // how clean a copy it is once the two are laid over each other.
        static string Compare(MicTap a, MicTap b, double t0)
        {
            int n = (int)(3.5 * Clock), lead = (int)(0.45 * Clock), span = (int)(0.9 * Clock);     // looks 450 ms either way
            double period = 1e7 / Clock;
            double[] x = new double[n], y = new double[n + span], c = new double[span];
            double power = 0;
            for (int k = 0; k < n; k++) { x[k] = At(a, t0 + k * period); power += x[k] * x[k]; }
            if (power <= 0) return "silent";
            for (int k = 0; k < n + span; k++) y[k] = At(b, t0 + (k - lead) * period);
            int best = 0;
            for (int lag = 0; lag < span; lag++)
            {
                double sum = 0;
                for (int k = 0; k < n; k++) sum += x[k] * y[k + lag];
                c[lag] = sum;
                if (sum > c[best]) best = lag;
            }
            double late = (best - lead + Vertex(c[Math.Max(0, best - 1)], c[best], c[Math.Min(span - 1, best + 1)])) * period;

            // In quarter-second pieces: nudge each piece into place (that movement is the wander), then
            // see what is left when one is taken from the other.
            int piece = (int)(0.25 * Clock);
            double left = 0, total = 0, low = 0, high = 0, worst = 0;
            double[] z = new double[piece + 2];
            for (int start = 0; start + piece <= n; start += piece)
            {
                for (int k = 0; k < piece + 2; k++) z[k] = At(b, t0 + (start + k - 1) * period + late);
                double before = 0, at = 0, after = 0;
                for (int k = 0; k < piece; k++) { before += x[start + k] * z[k]; at += x[start + k] * z[k + 1]; after += x[start + k] * z[k + 2]; }
                double nudge = Vertex(before, at, after);
                if (nudge < low) low = nudge;
                if (nudge > high) high = nudge;
                double xx = 0, xz = 0, zz = 0;
                for (int k = 0; k < piece; k++)
                {
                    double v = At(b, t0 + (start + k + nudge) * period + late);
                    xx += x[start + k] * x[start + k]; xz += x[start + k] * v; zz += v * v;
                }
                double gain = xx > 0 ? xz / xx : 0, r = zz - gain * xz;       // what the best-fitting copy leaves over
                left += Math.Max(0, r);
                total += zz;
                if (zz > 0 && r / zz > worst) worst = r / zz;
            }
            return (late / 1e4).ToString("0.000") + " ms later, wander " + (low * period / 10).ToString("0") + ".." + (high * period / 10).ToString("0") + " µs, copy " +
                (10 * Math.Log10(total / Math.Max(left, 1e-20))).ToString("0.0") + " dB clean (worst quarter-second " + (-10 * Math.Log10(Math.Max(worst, 1e-20))).ToString("0.0") + " dB)";
        }

        // Where the top of the curve through three neighbouring points lies, relative to the middle one.
        static double Vertex(double before, double at, double after)
        {
            double den = before - 2 * at + after;
            if (den == 0) return 0;
            double v = 0.5 * (before - after) / den;
            return v > 1 ? 1 : (v < -1 ? -1 : v);
        }

        // The recording's value at a moment on the PC clock (straight line between the two nearest samples).
        static double At(MicTap m, double time)
        {
            double i = (time - m.TimeOf(0)) / (m.TimeOf(1) - m.TimeOf(0));
            int i0 = (int)Math.Floor(i);
            if (i0 < 0 || i0 + 1 >= m.Count) return 0;
            double f = i - i0;
            return m.Data[i0] * (1 - f) + m.Data[i0 + 1] * f;
        }

        // A quiet chord of forty notes between 200 and 1500 Hz, as a WAV file in memory.
        static byte[] Chord(int rate, int seconds)
        {
            Random rnd = new Random(7);
            int tones = 40, n = rate * seconds;
            double[] freq = new double[tones], phase = new double[tones];
            for (int i = 0; i < tones; i++) { freq[i] = 200 * Math.Pow(7.5, (i + rnd.NextDouble()) / tones); phase[i] = rnd.NextDouble() * 2 * Math.PI; }
            System.IO.MemoryStream ms = new System.IO.MemoryStream();
            System.IO.BinaryWriter w = new System.IO.BinaryWriter(ms);
            w.Write(new char[] { 'R', 'I', 'F', 'F' }); w.Write(36 + n * 4); w.Write(new char[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
            w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(rate); w.Write(rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(new char[] { 'd', 'a', 't', 'a' }); w.Write(n * 4);
            for (int k = 0; k < n; k++)
            {
                double v = 0;
                for (int i = 0; i < tones; i++) v += Math.Sin(2 * Math.PI * freq[i] * k / rate + phase[i]);
                double fade = Math.Min(1, Math.Min(k, n - 1 - k) / (0.2 * rate));
                short sample = (short)(v / tones * 0.25 * fade * 32767);
                w.Write(sample);
                w.Write(sample);
            }
            w.Flush();
            return ms.ToArray();
        }
    }

    class DeviceInfo
    {
        public string Id;
        public string Name;
    }

    static class Devices
    {
        public static IMMDeviceEnumerator NewEnumerator()
        {
            return (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        }

        public static string DefaultRenderId(IMMDeviceEnumerator en)
        {
            IMMDevice dev = null;
            try
            {
                en.GetDefaultAudioEndpoint(0, 0, out dev);
                string id;
                dev.GetId(out id);
                return id;
            }
            finally { Native.Release(dev); }
        }

        public static List<DeviceInfo> ListRender(out string defaultId) { return List(0, out defaultId); }

        // flow 0 = speakers and other outputs, 1 = microphones
        public static List<DeviceInfo> List(int flow, out string defaultId)
        {
            List<DeviceInfo> list = new List<DeviceInfo>();
            IMMDeviceEnumerator en = NewEnumerator();
            IMMDeviceCollection col = null;
            try
            {
                defaultId = null;
                IMMDevice defDev = null;
                try { en.GetDefaultAudioEndpoint(flow, 0, out defDev); defDev.GetId(out defaultId); }
                catch { defaultId = null; }
                finally { Native.Release(defDev); }
                en.EnumAudioEndpoints(flow, Native.DEVICE_STATE_ACTIVE, out col);
                uint count;
                col.GetCount(out count);
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice dev = null;
                    IPropertyStore store = null;
                    try
                    {
                        col.Item(i, out dev);
                        DeviceInfo info = new DeviceInfo();
                        dev.GetId(out info.Id);
                        info.Name = info.Id;
                        dev.OpenPropertyStore(0, out store);
                        PROPERTYKEY key = new PROPERTYKEY();
                        key.fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"); // PKEY_Device_FriendlyName
                        key.pid = 14;
                        PROPVARIANT pv;
                        store.GetValue(ref key, out pv);
                        if (pv.vt == 31 && pv.p != IntPtr.Zero) info.Name = Marshal.PtrToStringUni(pv.p);
                        Native.PropVariantClear(ref pv);
                        list.Add(info);
                    }
                    catch { }
                    finally { Native.Release(store); Native.Release(dev); }
                }
            }
            finally { Native.Release(col); Native.Release(en); }
            return list;
        }
    }

    // ---------------------------------------------------------------- one speaker

    // Reading the source "between the samples". A speaker's clock never runs at exactly the source's rate,
    // so the point being read slides slowly between samples; this keeps the treble level whatever the offset.
    // (Windowed sinc: 24 taps, 128 offsets, the two nearest offsets blended.)
    static class Resampler
    {
        public const int Taps = 24, Half = 12, Phases = 128;
        public static readonly float[] Table = Build();

        static float[] Build()
        {
            float[] table = new float[(Phases + 1) * Taps];
            for (int p = 0; p <= Phases; p++)
            {
                double f = (double)p / Phases, sum = 0;
                double[] h = new double[Taps];
                for (int j = 0; j < Taps; j++)
                {
                    double x = (j - Half + 1) - f;                 // distance from the point being read, in samples
                    double u = x / Half;
                    double w = Math.Abs(u) >= 1 ? 0 : Bessel(6.5 * Math.Sqrt(1 - u * u)) / Bessel(6.5);
                    double s = Math.Abs(x) < 1e-9 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    h[j] = s * w;
                    sum += h[j];
                }
                for (int j = 0; j < Taps; j++) table[p * Taps + j] = (float)(h[j] / sum);
            }
            return table;
        }

        static double Bessel(double x)
        {
            double sum = 1, term = 1;
            for (int k = 1; k < 30; k++)
            {
                term *= (x / (2 * k)) * (x / (2 * k));
                sum += term;
            }
            return sum;
        }
    }

    // Test sweeps for one speaker, placed on the source's own timeline.
    class TestPlan
    {
        public long Start;      // source frame at which the first sweep begins
        public long Every;      // frames from one sweep to the next
        public int Count;
        public bool Down;       // falling instead of rising, so two speakers can be told apart
        public float Amp;
    }

    // Plays the captured sound on one device. Nothing here depends on how full a buffer happens to be:
    // each block is placed by asking the device how far it has really played, working out the exact
    // moment the next frame will come out, and taking the source frame that belongs to that moment.
    class Output
    {
        const int PadMs = 35;        // audio kept queued inside the device, against hiccups
        public const int SettlingMs = 2500;   // how long a device's clock takes to steady after it starts

        public string Id;
        public string Name;
        public volatile int DelayUs;            // this speaker's extra wait, in microseconds
        public volatile string Status = "";
        public volatile float Level;            // peak of the last block sent to the speaker, for the UI
        public volatile int Channel;            // 0 = full stereo, 1 = left channel only, 2 = right channel only
        public volatile TestPlan Plan;
        public volatile int Generation;         // counts stream starts; a Bluetooth speaker's lag changes with every one
        public volatile int Jumps, Underruns;   // for diagnostics

        readonly Engine engine;
        long runningSince;
        Thread thread;

        public Output(Engine engine) { this.engine = engine; }

        public double DelayMs
        {
            get { return DelayUs / 1000.0; }
            set { DelayUs = (int)Math.Round(value * 1000); }
        }

        // How long the device has been playing steadily (0 while it is still starting up).
        public double ReadyMs
        {
            get
            {
                long s = Interlocked.Read(ref runningSince);
                return s == 0 ? 0 : (Stopwatch.GetTimestamp() - s) * 1000.0 / Stopwatch.Frequency;
            }
        }

        public void Start()
        {
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
        }

        public void Join() { if (thread != null) thread.Join(3000); }

        void Loop()
        {
            IntPtr priority = Native.AudioPriority();
            while (engine.Running)
            {
                if (engine.Gen == 0) { Thread.Sleep(50); continue; }
                try { Session(); }
                catch (Exception) { Status = "Not connected - retrying"; }
                Interlocked.Exchange(ref runningSince, 0);
                for (int i = 0; i < 15 && engine.Running; i++) Thread.Sleep(100);
            }
            Status = "";
            Native.EndAudioPriority(priority);
        }

        void Session()
        {
            int gen, rate;
            engine.Format(out rate, out gen);
            if (Id == engine.ActiveSourceId)
            {
                // Rendering to the device we capture from would feed back on itself.
                Status = "This is the source - it plays directly";
                while (engine.Running && gen == engine.Gen && Id == engine.ActiveSourceId) Thread.Sleep(200);
                return;
            }

            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object clientObj = null, renderObj = null, clockObj = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                en = Devices.NewEnumerator();
                en.GetDevice(Id, out dev);
                dev.Activate(ref Native.IID_IAudioClient, Native.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                IAudioClient client = (IAudioClient)clientObj;

                // 32-bit float stereo at the source's rate; Windows converts to whatever the speaker wants.
                fmt = Marshal.AllocHGlobal(18);
                Marshal.WriteInt16(fmt, 0, 3);
                Marshal.WriteInt16(fmt, 2, 2);
                Marshal.WriteInt32(fmt, 4, rate);
                Marshal.WriteInt32(fmt, 8, rate * 8);
                Marshal.WriteInt16(fmt, 12, 8);
                Marshal.WriteInt16(fmt, 14, 32);
                Marshal.WriteInt16(fmt, 16, 0);
                client.Initialize(0, Native.FLAG_AUTOCONVERT, 1000000, 0, fmt, IntPtr.Zero);

                uint bufferFrames;
                client.GetBufferSize(out bufferFrames);
                client.GetService(ref Native.IID_IAudioRenderClient, out renderObj);
                IAudioRenderClient render = (IAudioRenderClient)renderObj;

                IAudioClock clock = null;
                ulong clockFreq = 0;
                try
                {
                    client.GetService(ref Native.IID_IAudioClock, out clockObj);
                    clock = (IAudioClock)clockObj;
                    clock.GetFrequency(out clockFreq);
                    if (clockFreq == 0) clock = null;
                }
                catch { clock = null; }

                int padTarget = Math.Min((int)bufferFrames, rate * PadMs / 1000);
                int minWrite = rate / 500;
                int fadeLen = rate * 8 / 1000;
                int sweepLen = (int)(Sweep.Seconds * rate);
                int clickLen = rate * 30 / 1000;
                float duckStep = 1f / (0.025f * rate);
                float[] tmp = new float[bufferFrames * 2];
                float[] sinc = Resampler.Table;

                // The device's clock: devPos frames had been played at PC time devTime, moving at devRate frames per tick.
                double devPos = 0, devTime = 0, devRate = rate / 1e7, lastStamp = -1;
                bool devLocked = false;
                // Where in the source we are reading, and the crossfade used whenever that has to jump.
                double rp = 0, rpOld = 0, lastLatency = -1;
                bool locked = false, fadeFromSilence = true;
                int fadeLeft = 0;
                float duck = 1f;
                long written = 0;

                client.Start();
                Generation++;

                while (engine.Running && gen == engine.Gen && Id != engine.ActiveSourceId)
                {
                    Thread.Sleep(3);
                    uint padding;
                    client.GetCurrentPadding(out padding);

                    // 1. Ask the device how far it has got.
                    double seenPos = -1, seenAt = 0;
                    if (clock != null)
                    {
                        ulong pos, stamp;
                        if (clock.GetPosition(out pos, out stamp) == 0 && stamp != 0)
                        {
                            seenPos = (double)pos * rate / clockFreq;
                            seenAt = stamp;
                        }
                    }
                    else if (written > 0)
                    {
                        seenPos = written - padding - rate * 0.015;
                        seenAt = Native.Now();
                    }
                    if (seenPos > 0 && seenAt != lastStamp)
                    {
                        lastStamp = seenAt;
                        if (!devLocked)
                        {
                            devPos = seenPos;
                            devTime = seenAt;
                            devLocked = true;
                            Interlocked.Exchange(ref runningSince, Stopwatch.GetTimestamp());
                        }
                        else
                        {
                            double predicted = devPos + (seenAt - devTime) * devRate;
                            double err = seenPos - predicted;
                            double tolerance = rate * (clock != null ? 0.004 : 0.030);
                            if (Math.Abs(err) > tolerance)
                            {
                                // The device stumbled (it ran dry, or Bluetooth hiccupped): start counting afresh.
                                devPos = seenPos;
                                devTime = seenAt;
                                Underruns++;
                                Interlocked.Exchange(ref runningSince, Stopwatch.GetTimestamp());
                            }
                            else
                            {
                                double a = clock != null ? 0.05 : 0.01, b = clock != null ? 0.0005 : 0.00001;
                                double dt = seenAt - devTime;
                                devPos = predicted + a * err;
                                if (dt > 0) devRate += b * err / dt;
                                double nominal = rate / 1e7;
                                if (devRate > nominal * 1.001) devRate = nominal * 1.001;
                                if (devRate < nominal * 0.999) devRate = nominal * 0.999;
                                devTime = seenAt;
                            }
                        }
                    }

                    int want = padTarget - (int)padding;
                    if (want < minWrite) continue;

                    // 2. Work out which source frames belong in this block.
                    float[] ring;
                    int cap, viewGen;
                    long head, anchorIndex;
                    double anchorTime, ticksPerFrame;
                    engine.View(out ring, out cap, out head, out anchorIndex, out anchorTime, out ticksPerFrame, out viewGen);
                    bool usable = devLocked && ring != null && viewGen == gen;
                    float peak = 0;
                    bool heard = false;
                    if (!usable)
                    {
                        Array.Clear(tmp, 0, want * 2);
                        locked = false;
                    }
                    else
                    {
                        double playAt = devTime + (written - devPos) / devRate;         // when the first frame of this block comes out
                        double latency = (engine.BaseMs * 1000.0 + engine.PadUs + DelayUs) * 10.0;     // ticks
                        double target = anchorIndex + (playAt - latency - anchorTime) / ticksPerFrame;
                        double step = 1.0 / (devRate * ticksPerFrame);                  // source frames per output frame
                        bool jump = !locked;
                        if (locked)
                        {
                            double off = rp - target;                                   // + = we are playing too early
                            // While the device's clock is still settling (just started, or just stumbled) any
                            // error is put right at once; after that only a big one is, and the rest is steered out.
                            double limit = ReadyMs < SettlingMs ? 0.0015 : 0.012;
                            if (latency != lastLatency && Math.Abs(off) > rate * 0.001) jump = true;
                            else if (Math.Abs(off) > rate * limit) jump = true;
                            else
                            {
                                // Small errors are steered out gently: at most 0.15 % faster or slower.
                                double adj = off / rate;
                                if (adj > 0.0015) adj = 0.0015; else if (adj < -0.0015) adj = -0.0015;
                                step *= 1.0 - adj;
                            }
                        }
                        lastLatency = latency;
                        if (jump)
                        {
                            fadeFromSilence = !locked;
                            rpOld = rp;
                            rp = target;
                            fadeLeft = fadeLen;
                            if (locked) Jumps++;
                            locked = true;
                        }

                        float duckTarget = engine.Duck ? 0f : 1f;
                        TestPlan plan = Plan;
                        bool click = engine.ClickMode;
                        double clickPhase = click ? rp % rate : 0;
                        int channel = Channel;
                        long oldest = head - cap + 1;
                        long starved = 0;
                        for (int i = 0; i < want; i++)
                        {
                            float l = 0, r = 0;
                            long i0 = (long)rp;
                            if (i0 + Resampler.Half + 1 < head)
                            {
                                if (i0 - Resampler.Half > oldest)
                                {
                                    // The value "between the samples" at rp, from the samples either side of it.
                                    double ph = (rp - i0) * Resampler.Phases;
                                    int p = (int)ph;
                                    float blend = (float)(ph - p);
                                    int t = p * Resampler.Taps;
                                    int k = (int)((i0 - Resampler.Half + 1) % cap);
                                    if (k + Resampler.Taps <= cap)
                                    {
                                        int q = 2 * k;
                                        for (int j = 0; j < Resampler.Taps; j++)
                                        {
                                            float c = sinc[t + j];
                                            c += (sinc[t + Resampler.Taps + j] - c) * blend;
                                            l += ring[q] * c;
                                            r += ring[q + 1] * c;
                                            q += 2;
                                        }
                                    }
                                    else
                                    {
                                        for (int j = 0; j < Resampler.Taps; j++)
                                        {
                                            float c = sinc[t + j];
                                            c += (sinc[t + Resampler.Taps + j] - c) * blend;
                                            int q = 2 * ((k + j) % cap);
                                            l += ring[q] * c;
                                            r += ring[q + 1] * c;
                                        }
                                    }
                                    heard = true;
                                }
                            }
                            else starved = i0 + Resampler.Half + 2;

                            if (fadeLeft > 0)
                            {
                                // Slide from where we were reading to where we should be, instead of clicking.
                                float w = 1f - (float)fadeLeft / fadeLen;
                                float ol = 0, or = 0;
                                if (!fadeFromSilence)
                                {
                                    long j0 = (long)rpOld;
                                    if (j0 + 1 < head && j0 > oldest)
                                    {
                                        int q = (int)(j0 % cap);
                                        ol = ring[2 * q];
                                        or = ring[2 * q + 1];
                                    }
                                    rpOld += step;
                                }
                                l = l * w + ol * (1f - w);
                                r = r * w + or * (1f - w);
                                fadeLeft--;
                            }

                            if (duck != duckTarget)
                            {
                                duck += duck < duckTarget ? duckStep : -duckStep;
                                if (duck > 1f) duck = 1f; else if (duck < 0f) duck = 0f;
                            }
                            l *= duck;
                            r *= duck;
                            if (channel == 1) r = l; else if (channel == 2) l = r;

                            if (plan != null)
                            {
                                double rel = rp - plan.Start;
                                if (rel >= 0)
                                {
                                    long n = (long)(rel / plan.Every);
                                    double j = rel - (double)n * plan.Every;
                                    if (n < plan.Count && j < sweepLen)
                                    {
                                        float s = plan.Amp * (float)Sweep.At(j / rate, false, plan.Down);
                                        l += s;
                                        r += s;
                                    }
                                }
                            }
                            if (click)
                            {
                                // Sync assist: a tick at the same instant of the timeline on every speaker.
                                if (clickPhase < clickLen)
                                {
                                    float s = (float)(Math.Sin(2 * Math.PI * 1500 * clickPhase / rate) * Math.Exp(-clickPhase / (rate * 0.006)) * 0.6);
                                    l += s;
                                    r += s;
                                }
                                clickPhase += step;
                                if (clickPhase >= rate) clickPhase -= rate;
                            }

                            tmp[2 * i] = l;
                            tmp[2 * i + 1] = r;
                            float m = l < 0 ? -l : l;
                            if (m > peak) peak = m;
                            m = r < 0 ? -r : r;
                            if (m > peak) peak = m;
                            rp += step;
                        }
                        if (starved > 0) engine.Starved(starved);
                    }

                    IntPtr data;
                    render.GetBuffer((uint)want, out data);
                    Marshal.Copy(tmp, 0, data, want * 2);
                    render.ReleaseBuffer((uint)want, 0);
                    written += want;
                    Level = peak;
                    Status = heard ? "Playing" : "Connected - waiting for sound";
                }
                try { client.Stop(); } catch { }
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeHGlobal(fmt);
                Native.Release(clockObj);
                Native.Release(renderObj);
                Native.Release(clientObj);
                Native.Release(dev);
                Native.Release(en);
            }
        }
    }

    // Halves (or quarters) the sample rate of a stereo stream, first removing what the lower rate can't carry.
    class Decimator
    {
        readonly int factor, taps;
        readonly float[] coef;
        float[] buf = new float[0];
        int have;                               // frames at the start of buf left over from earlier packets
        int next;                               // where in buf the next output frame's window begins
        public float[] Out = new float[0];

        public Decimator(int factor)
        {
            this.factor = factor;
            taps = 48 * factor + 1;
            coef = new float[taps];
            double fc = 0.45 / factor, sum = 0;     // cut-off, as a fraction of the incoming sample rate
            for (int i = 0; i < taps; i++)
            {
                double x = i - (taps - 1) / 2.0;
                double s = x == 0 ? 2 * fc : Math.Sin(2 * Math.PI * fc * x) / (Math.PI * x);
                double w = 0.42 - 0.5 * Math.Cos(2 * Math.PI * i / (taps - 1)) + 0.08 * Math.Cos(4 * Math.PI * i / (taps - 1));
                coef[i] = (float)(s * w);
                sum += coef[i];
            }
            for (int i = 0; i < taps; i++) coef[i] = (float)(coef[i] / sum);
        }

        // Returns how many frames were written to Out. `centre` is where the first of them sits, in
        // incoming frames counted from the first frame of this packet (it can be slightly negative).
        public int Run(float[] input, int n, out double centre)
        {
            int total = have + n;
            if (buf.Length < total * 2)
            {
                float[] bigger = new float[total * 2 + 4096];
                Array.Copy(buf, bigger, have * 2);
                buf = bigger;
            }
            Array.Copy(input, 0, buf, have * 2, n * 2);
            if (Out.Length < (n / factor + 2) * 2) Out = new float[(n / factor + 2) * 2 + 1024];
            centre = next + (taps - 1) / 2.0 - have;
            int count = 0;
            while (next + taps <= total)
            {
                float l = 0, r = 0;
                int p = next * 2;
                for (int k = 0; k < taps; k++)
                {
                    float c = coef[k];
                    l += buf[p] * c;
                    r += buf[p + 1] * c;
                    p += 2;
                }
                Out[2 * count] = l;
                Out[2 * count + 1] = r;
                count++;
                next += factor;
            }
            int keep = total - next;
            if (keep > 0) Array.Copy(buf, next * 2, buf, 0, keep * 2); else keep = 0;
            next -= total - keep;
            have = keep;
            return count;
        }
    }

    // ---------------------------------------------------------------- capture + the shared timeline

    // Captures the source and keeps it in one ring that every speaker reads from. Each captured frame has
    // a number, and the numbers run in a straight line against the PC clock (silence is filled in when
    // the source pauses), so "the frame that belongs to this instant" is the same for every speaker.
    class Engine
    {
        public volatile string SourceId;        // null = follow the Windows default output
        public List<Output> Outputs = new List<Output>();
        public volatile bool Running;
        public volatile int SampleRate;
        public volatile string ActiveSourceId;
        public volatile string CaptureStatus = "";
        public volatile bool ClickMode;         // sync assist: a click every second on every speaker
        public volatile bool Duck;              // the programme is faded out while test sweeps play
        public volatile int BaseMs = 70;        // from "captured" to "played", before a speaker's own delay
        public volatile int LateEvents;         // for diagnostics
        public readonly float[] Mono = new float[4096]; // most recent source audio, for the spectrum
        public volatile int MonoPos;
        public volatile string AutoSourceId;    // "follow the sound": device to capture when SourceId is null
        public volatile int PadUs;              // extra wait added to every speaker alike (microseconds): holds the lip-sync delay at a round figure
        public double CommonMs { get { return BaseMs + PadUs / 1000.0; } }   // what every speaker waits, before its own delay

        readonly object sync = new object();
        float[] ring;
        int cap, ringGen, ringRate;
        long head, anchorIndex, starvedUpTo;
        double anchorTime, ticksPerFrame;
        long lastSignal;
        int lateCount;
        long lateWindow;
        Thread thread;

        public double SecondsSinceSignal()
        {
            return (Stopwatch.GetTimestamp() - lastSignal) / (double)Stopwatch.Frequency;
        }

        // The ring's sample rate and which ring it is (0 until the source has been opened). Speakers reopen
        // their streams only when this changes.
        public void Format(out int rate, out int gen)
        {
            lock (sync) { rate = ringRate; gen = ringGen; }
        }

        public int Gen { get { lock (sync) { return ringGen; } } }

        // What a speaker needs to place a block: the ring and the line that ties frame numbers to the PC clock.
        public void View(out float[] ringOut, out int capOut, out long headOut, out long anchorIndexOut, out double anchorTimeOut, out double ticksPerFrameOut, out int gen)
        {
            lock (sync)
            {
                ringOut = ring;
                capOut = cap;
                headOut = head;
                anchorIndexOut = anchorIndex;
                anchorTimeOut = anchorTime;
                ticksPerFrameOut = ticksPerFrame;
                gen = ringGen;
            }
        }

        // The source frame that belongs to a moment on the PC clock, and the other way round.
        public double IndexAt(double time)
        {
            lock (sync) { return ticksPerFrame <= 0 ? 0 : anchorIndex + (time - anchorTime) / ticksPerFrame; }
        }

        public double TimeAt(double index)
        {
            lock (sync) { return anchorTime + (index - anchorIndex) * ticksPerFrame; }
        }

        // A speaker needed frames up to here and they had not been captured yet.
        public void Starved(long upTo)
        {
            lock (sync) { if (upTo > starvedUpTo) starvedUpTo = upTo; }
        }

        void Silence(long frames)
        {
            if (frames >= cap) Array.Clear(ring, 0, ring.Length);
            else
            {
                int w = (int)(head % cap), first = (int)Math.Min(frames, cap - w);
                Array.Clear(ring, 2 * w, 2 * first);
                if (frames > first) Array.Clear(ring, 0, 2 * (int)(frames - first));
            }
            head += frames;
        }

        // Everything headed for the speakers passes through here. `stamp` is the PC-clock time Windows
        // gave the first frame of the packet.
        void Feed(float[] stereo, int n, int rate, double stamp)
        {
            float pk = 0;
            for (int i = 0; i < n * 2; i += 16) { float v = stereo[i]; if (v < 0) v = -v; if (v > pk) pk = v; }
            if (pk > 0.0005f) lastSignal = Stopwatch.GetTimestamp();

            int pos = MonoPos;
            for (int i = 0; i < n; i++)
            {
                Mono[pos & 4095] = (stereo[2 * i] + stereo[2 * i + 1]) * 0.5f;
                pos++;
            }
            MonoPos = pos & 4095;

            lock (sync)
            {
                double predicted = anchorTime + (head - anchorIndex) * ticksPerFrame;
                double err = stamp - predicted;
                // Stamps normally land within a fraction of a millisecond of the line; 5 ms off is a break in the sound.
                if (err > 50000)
                {
                    // The source was paused for a while: the missing stretch is silence, and the line carries on.
                    Silence((long)Math.Round(err / ticksPerFrame));
                    starvedUpTo = 0;
                }
                else if (err < -50000)
                {
                    // The stamps stepped backwards (a different source device): start the line again from here.
                    anchorIndex = head;
                    anchorTime = stamp;
                    starvedUpTo = 0;
                }
                else
                {
                    if (starvedUpTo > head)
                    {
                        // A speaker wanted this packet before it arrived. If that keeps happening, everything waits a little longer.
                        LateEvents++;
                        long now = Stopwatch.GetTimestamp();
                        if (now - lateWindow > 10 * Stopwatch.Frequency) { lateWindow = now; lateCount = 0; }
                        if (++lateCount >= 3 && BaseMs < 160) { BaseMs = BaseMs + 15; lateCount = 0; }
                    }
                    starvedUpTo = 0;
                    // Follow the source's clock: nudge the line towards each stamp, and its slope towards the true rate.
                    // Gently - a virtual device's stamps wobble by a quarter of a millisecond, and the speakers
                    // should follow the steady line underneath, not the wobble.
                    anchorTime = predicted + 0.01 * err;
                    anchorIndex = head;
                    ticksPerFrame += 0.000025 * err / n;
                    double nominal = 1e7 / rate;
                    if (ticksPerFrame > nominal * 1.001) ticksPerFrame = nominal * 1.001;
                    if (ticksPerFrame < nominal * 0.999) ticksPerFrame = nominal * 0.999;
                }
                int w = (int)(head % cap), first = Math.Min(n, cap - w);
                Array.Copy(stereo, 0, ring, 2 * w, 2 * first);
                if (n > first) Array.Copy(stereo, 2 * first, ring, 0, 2 * (n - first));
                head += n;
            }
        }

        public void Start()
        {
            Running = true;
            Native.timeBeginPeriod(1);
            thread = new Thread(Loop);
            thread.IsBackground = true;
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
            foreach (Output o in Outputs) o.Start();
        }

        public void Stop()
        {
            if (!Running) return;
            Running = false;
            if (thread != null) thread.Join(3000);
            foreach (Output o in Outputs) o.Join();
            Native.timeEndPeriod(1);
        }

        void Loop()
        {
            IntPtr priority = Native.AudioPriority();
            while (Running)
            {
                bool ok = false;
                try { CaptureSession(); ok = true; }
                catch (Exception ex) { CaptureStatus = "Source unavailable - retrying (" + ex.Message + ")"; }
                if (!ok) for (int i = 0; i < 15 && Running; i++) Thread.Sleep(100);
            }
            CaptureStatus = "";
            Native.EndAudioPriority(priority);
        }

        void CaptureSession()
        {
            IMMDeviceEnumerator en = null;
            IMMDevice dev = null;
            object clientObj = null, captureObj = null;
            IntPtr mix = IntPtr.Zero;
            try
            {
                en = Devices.NewEnumerator();
                string want = SourceId ?? AutoSourceId;
                if (want == null) en.GetDefaultAudioEndpoint(0, 0, out dev);
                else en.GetDevice(want, out dev);
                string id;
                dev.GetId(out id);

                dev.Activate(ref Native.IID_IAudioClient, Native.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                IAudioClient client = (IAudioClient)clientObj;
                client.GetMixFormat(out mix);
                int tag = (ushort)Marshal.ReadInt16(mix, 0);
                int channels = Marshal.ReadInt16(mix, 2);
                int rate = Marshal.ReadInt32(mix, 4);
                int bits = Marshal.ReadInt16(mix, 14);
                if (tag == 0xFFFE) tag = Marshal.ReadInt32(mix, 24); // first field of the SubFormat GUID
                bool isFloat = tag == 3 && bits == 32;
                bool isInt16 = tag == 1 && bits == 16;
                if (!isFloat && !isInt16) throw new Exception("unsupported source format");

                // A source faster than 48 kHz is brought down to 44.1 or 48 kHz. Nothing a speaker can play is
                // lost, and moving between such a source and an ordinary one no longer restarts the speakers.
                int sourceRate = rate, factor = 1;
                while (sourceRate / factor >= 64000) factor *= 2;
                rate = sourceRate / factor;
                Decimator decimator = factor > 1 ? new Decimator(factor) : null;

                client.Initialize(0, Native.FLAG_LOOPBACK, 2000000, 0, mix, IntPtr.Zero);
                client.GetService(ref Native.IID_IAudioCaptureClient, out captureObj);
                IAudioCaptureClient capture = (IAudioCaptureClient)captureObj;

                // The speakers only have to reopen (which re-rolls a Bluetooth speaker's lag) when the
                // sample rate changes; switching between sources of the same rate leaves them running.
                if (rate != ringRate || ring == null)
                {
                    lock (sync)
                    {
                        cap = rate * 4;
                        ring = new float[cap * 2];
                        head = cap;
                        anchorIndex = head;
                        anchorTime = Native.Now();
                        ticksPerFrame = 1e7 / rate;
                        starvedUpTo = 0;
                        ringRate = rate;
                        ringGen++;
                    }
                    SampleRate = rate;
                }
                ActiveSourceId = id;
                CaptureStatus = "Capturing at " + sourceRate + " Hz";

                float[] fbuf = new float[0];
                short[] sbuf = new short[0];
                float[] stereo = new float[0];
                Stopwatch defaultCheck = Stopwatch.StartNew();
                client.Start();
                try
                {
                    while (Running)
                    {
                        Thread.Sleep(2);
                        uint next;
                        capture.GetNextPacketSize(out next);
                        while (next > 0)
                        {
                            IntPtr data; uint frames, flags; ulong p1, p2;
                            capture.GetBuffer(out data, out frames, out flags, out p1, out p2);
                            int n = (int)frames;
                            int total = n * channels;
                            if (fbuf.Length < total) fbuf = new float[total];
                            if (stereo.Length < n * 2) stereo = new float[n * 2];
                            if ((flags & Native.BUFFER_SILENT) != 0)
                            {
                                Array.Clear(fbuf, 0, total);
                            }
                            else if (isFloat)
                            {
                                Marshal.Copy(data, fbuf, 0, total);
                            }
                            else
                            {
                                if (sbuf.Length < total) sbuf = new short[total];
                                Marshal.Copy(data, sbuf, 0, total);
                                for (int i = 0; i < total; i++) fbuf[i] = sbuf[i] / 32768f;
                            }
                            capture.ReleaseBuffer(frames);

                            for (int i = 0; i < n; i++)
                            {
                                int s = i * channels;
                                float l = fbuf[s];
                                float r = channels > 1 ? fbuf[s + 1] : l;
                                if (channels >= 6)
                                {
                                    // 5.1 / 7.1 source: fold centre and surrounds into the stereo pair
                                    float c = fbuf[s + 2] * 0.707f;
                                    l += c + fbuf[s + 4] * 0.5f;
                                    r += c + fbuf[s + 5] * 0.5f;
                                }
                                stereo[2 * i] = l;
                                stereo[2 * i + 1] = r;
                            }
                            if (n > 0)
                            {
                                double stamp = p2 != 0 ? (double)p2 : Native.Now() - n * 1e7 / sourceRate;
                                if (decimator == null) Feed(stereo, n, rate, stamp);
                                else
                                {
                                    double centre;
                                    int made = decimator.Run(stereo, n, out centre);
                                    if (made > 0) Feed(decimator.Out, made, rate, stamp + centre * 1e7 / sourceRate);
                                }
                            }
                            capture.GetNextPacketSize(out next);
                        }

                        if ((SourceId ?? AutoSourceId) != want) return;    // asked to listen somewhere else
                        if (want == null && defaultCheck.ElapsedMilliseconds > 2000)
                        {
                            defaultCheck.Restart();
                            if (Devices.DefaultRenderId(en) != id) return; // default output changed: reopen
                        }
                    }
                }
                finally { try { client.Stop(); } catch { } }
            }
            finally
            {
                if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
                Native.Release(captureObj);
                Native.Release(clientObj);
                Native.Release(dev);
                Native.Release(en);
            }
        }
    }

}
