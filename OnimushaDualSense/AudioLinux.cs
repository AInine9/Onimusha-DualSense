using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OnimushaDualSense;

/// <summary>
/// Linux PortAudio output. Identical architecture to the Windows class in
/// Devices.cs: a 256-frame float32 callback through the Mixer, device
/// discovery by name and channel count, and a progress watchdog. Selects
/// the ALSA host API instead of WASAPI and the system libportaudio instead
/// of the bundled Windows build.
/// </summary>
sealed class Audio : IDisposable
{
    // PortAudio's ALSA host API type code (verified against the system
    // libportaudio; Windows builds of the original mod filter on WASAPI (13)).
    const int HostApiAlsa = 8;
    const string Dll = "libportaudio.so.2";
    [StructLayout(LayoutKind.Sequential)] struct DeviceInfo
    { public int Version; public nint Name; public int HostApi, Inputs, Outputs; public double LowInput, LowOutput, HighInput, HighOutput, Rate; }
    [StructLayout(LayoutKind.Sequential)] struct HostInfo { public int Version, Type; public nint Name; public int Count, Input, Output; }
    [StructLayout(LayoutKind.Sequential)] struct Parameters { public int Device, Channels; public uint Format; public double Latency; public nint Specific; }
    [StructLayout(LayoutKind.Sequential)] struct CallbackTiming { public double Input, Current, Output; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Callback(nint input, nint output, uint frames, nint timing, uint flags, nint user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_Initialize();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_Terminate();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_GetDeviceCount();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern nint Pa_GetDeviceInfo(int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern nint Pa_GetHostApiInfo(int index);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern nint Pa_GetErrorText(int code);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_OpenStream(out nint stream, nint input, ref Parameters output, double rate, uint frames, uint flags, Callback callback, nint data);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_StartStream(nint stream);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_AbortStream(nint stream);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_CloseStream(nint stream);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern int Pa_IsStreamActive(nint stream);
    readonly Callback callback;
    readonly float[] buffer = new float[256 * 4];
    nint stream;
    bool initialized;
    int underflows;
    Exception? error;
    readonly AudioProgressWatchdog progress = new();
    double lastCallback = Files.Now, callbackLatency = double.NaN, expectedLatency;
    public int Underflows => Volatile.Read(ref underflows);
    static void Check(int code) { if (code < 0) throw new InvalidOperationException($"PortAudio {code}: {Marshal.PtrToStringUTF8(Pa_GetErrorText(code))}"); }
    public double OutputLatency
    {
        get { double value = Volatile.Read(ref callbackLatency); return double.IsFinite(value) && value > 0 ? value : expectedLatency; }
    }
    public static bool IsDualSenseOutputName(string name) =>
        name.Contains("DualSense", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Wireless Controller", StringComparison.OrdinalIgnoreCase);
    public static void Diagnose()
    {
        bool initialized = false;
        try
        {
            Check(Pa_Initialize()); initialized = true;
            int count = Pa_GetDeviceCount(); Check(count);
            Console.WriteLine($"PortAudio devices: {count}");
            for (int i = 0; i < count; i++)
            {
                var d = Marshal.PtrToStructure<DeviceInfo>(Pa_GetDeviceInfo(i));
                var host = Marshal.PtrToStructure<HostInfo>(Pa_GetHostApiInfo(d.HostApi));
                string name = Marshal.PtrToStringUTF8(d.Name) ?? "";
                string hostName = Marshal.PtrToStringUTF8(host.Name) ?? "";
                Console.WriteLine($"Audio device {i}: host={hostName} type={host.Type} inputs={d.Inputs} outputs={d.Outputs} dualsense={IsDualSenseOutputName(name)} name={name}");
            }
        }
        finally { if (initialized) Pa_Terminate(); }
    }
    [StructLayout(LayoutKind.Sequential)] struct StreamInfo { public int Version; public double InputLatency, OutputLatency, Rate; }
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] static extern nint Pa_GetStreamInfo(nint stream);
    public Audio(Mixer mixer, bool normalOutput = false)
    {
        float[] stereo = new float[256 * 2];
        callback = (input, output, frames, timing, flags, user) =>
        {
            try
            {
                if (frames != 256) throw new InvalidOperationException("Unexpected audio buffer size");
                if (flags != 0) Interlocked.Increment(ref underflows);
                double now = Files.Now;
                Volatile.Write(ref lastCallback, now);
                if (timing != 0)
                {
                    var time = Marshal.PtrToStructure<CallbackTiming>(timing);
                    Volatile.Write(ref callbackLatency, time.Output - time.Current);
                }
                mixer.Fill(buffer, (int)frames, now);
                if (normalOutput) { for (int i = 0; i < 256; i++) { stereo[i * 2] = buffer[i * 4 + 2]; stereo[i * 2 + 1] = buffer[i * 4 + 3]; } Marshal.Copy(stereo, 0, output, stereo.Length); }
                else Marshal.Copy(buffer, 0, output, buffer.Length);
                return 0;
            }
            catch (Exception e) { error = e; return 2; }
        };
        try
        {
            Check(Pa_Initialize()); initialized = true;
            int count = Pa_GetDeviceCount(); Check(count);
            var found = new List<(int Index, DeviceInfo Info)>();
            for (int i = 0; i < count; i++)
            {
                var d = Marshal.PtrToStructure<DeviceInfo>(Pa_GetDeviceInfo(i));
                var host = Marshal.PtrToStructure<HostInfo>(Pa_GetHostApiInfo(d.HostApi));
                if (normalOutput ? host.Type == HostApiAlsa && host.Output == i && d.Outputs >= 2 : d.Outputs == 4 && host.Type == HostApiAlsa && IsDualSenseOutputName(Marshal.PtrToStringUTF8(d.Name) ?? "")) found.Add((i, d));
            }
            if (found.Count != 1) throw new InvalidOperationException($"Expected one four-channel DualSense ALSA device; found {found.Count}");
            var parameters = new Parameters { Device = found[0].Index, Channels = normalOutput ? 2 : 4, Format = 1, Latency = found[0].Info.LowOutput };
            Check(Pa_OpenStream(out stream, 0, ref parameters, 48000, 256, 0, callback, 0)); Check(Pa_StartStream(stream));
            expectedLatency = Marshal.PtrToStructure<StreamInfo>(Pa_GetStreamInfo(stream)).OutputLatency;
            // Discovery/open can be slow. Give a newly started stream its full
            // progress window rather than timing it from object construction.
            lastCallback = Files.Now;
        }
        catch { Dispose(); throw; }
    }
    public void CheckHealth()
    {
        if (error != null) throw new AudioCallbackException(error);
        int state = Pa_IsStreamActive(stream);
        if (state < 0)
        {
            try { Check(state); }
            catch (InvalidOperationException e) { throw new AudioDeviceUnavailableException(e.Message, e); }
        }
        if (state == 0) throw new AudioDeviceUnavailableException("Audio device disconnected or stopped");
        // An active PortAudio stream can still stop making progress or build
        // latency. Reuse the existing sink recovery path in both cases.
        string? failure = progress.Check(Files.Now, Volatile.Read(ref lastCallback),
            Volatile.Read(ref callbackLatency), expectedLatency);
        if (failure != null) throw new AudioDeviceUnavailableException(failure);
    }
    public void Dispose()
    {
        if (stream != 0) { Pa_AbortStream(stream); Pa_CloseStream(stream); stream = 0; }
        if (initialized) { Pa_Terminate(); initialized = false; }
        GC.KeepAlive(callback);
    }
}
