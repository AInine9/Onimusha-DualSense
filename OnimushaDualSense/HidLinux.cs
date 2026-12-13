using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OnimushaDualSense;

/// <summary>
/// Linux hidraw implementation of the DualSense HID transport. Same surface
/// as the Windows class in Devices.cs: static Find/Supported/ClassifyPath
/// plus instance Send/Dispose and the IBluetoothHapticsOutput hooks.
/// </summary>
sealed class Hid : IHidOutput, IBluetoothHapticsOutput
{
    readonly int fd;
    readonly int reportLength;
    readonly HidTransport transport;
    readonly string path;
    byte sequence;
    byte hapticsSequence;
    byte hapticsCounter;
    public record Device(string Path, ushort Product, int ReportLength, HidTransport Transport)
    {
        public string Model => Product == 0x0df2 ? "DualSense Edge" : "DualSense";
    }
    // hidraw paths are plain /dev/hidrawN nodes with no bus information; the
    // transport comes from the sysfs uevent HID_ID at enumeration time. Kept
    // for the shared Supported() overloads used by callers that pass a bus path.
    public static HidTransport? ClassifyPath(string path) =>
        path.Contains(":0005:", StringComparison.Ordinal) ? HidTransport.Bluetooth :
        path.Contains(":0003:", StringComparison.Ordinal) ? HidTransport.Usb : null;
    public static bool IsBluetoothPath(string path) => ClassifyPath(path) == HidTransport.Bluetooth;
    public static bool Supported(string path, ushort vendor, ushort product, int usage, int page, int length) =>
        Supported(ClassifyPath(path), vendor, product, usage, page, length);
    public static bool Supported(HidTransport? transport, ushort vendor, ushort product, int usage, int page, int length) =>
        transport is not null && vendor == 0x054c && product is 0x0ce6 or 0x0df2 && usage == 5 && page == 1 &&
        (transport == HidTransport.Bluetooth ? length >= 78 : length is >= 48 and <= 64);
    public static bool Supported(ushort vendor, ushort product, int usage, int page, int length) =>
        Supported(HidTransport.Usb, vendor, product, usage, page, length);
    public static byte[] PadReport(byte[] report, int length)
    {
        if (report.Length != 48 || length is < 48 or > 64) throw new InvalidDataException("Unsupported USB report length");
        if (length == report.Length) return report;
        var padded = new byte[length]; report.CopyTo(padded, 0); return padded;
    }
    [DllImport("libc", SetLastError = true)] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int write(int fd, nint buffer, int count);
    [DllImport("libc", SetLastError = true)] static extern int close(int fd);

    static Win32Exception Errno() => new(Marshal.GetLastWin32Error(), $"errno {Marshal.GetLastWin32Error()}");

    /// <summary>Probes one /sys/class/hidraw/hidrawN node via its uevent file.</summary>
    static (ushort BusType, ushort Vendor, ushort Product, string Name)? Probe(string sysfsNode)
    {
        string uevent = Path.Combine(sysfsNode, "device", "uevent");
        if (!File.Exists(uevent)) return null;
        ushort bus = 0, vendor = 0, product = 0; string name = "";
        foreach (string line in File.ReadLines(uevent))
        {
            // HID_ID=<bus>:<vendor>:<product> in hex, e.g. 0003:0000054C:00000CE6.
            if (line.StartsWith("HID_ID=", StringComparison.Ordinal))
            {
                string[] parts = line["HID_ID=".Length..].Split(':');
                if (parts.Length != 3) continue;
                bus = ushort.Parse(parts[0], System.Globalization.NumberStyles.HexNumber);
                vendor = ushort.Parse(parts[1], System.Globalization.NumberStyles.HexNumber);
                product = ushort.Parse(parts[2], System.Globalization.NumberStyles.HexNumber);
            }
            else if (line.StartsWith("HID_NAME=", StringComparison.Ordinal)) name = line["HID_NAME=".Length..];
        }
        return (bus, vendor, product, name);
    }

    /// <summary>Enumerates DualSense hidraw nodes across USB and Bluetooth.</summary>
    public static List<Device> Find()
    {
        var found = new List<Device>();
        foreach (string sysfsNode in Directory.GetFileSystemEntries("/sys/class/hidraw", "hidraw*").Order(StringComparer.Ordinal))
        {
            string dev = "/dev/" + Path.GetFileName(sysfsNode);
            if (!File.Exists(dev)) continue;
            (ushort BusType, ushort Vendor, ushort Product, string Name)? probed;
            try { probed = Probe(sysfsNode); }
            catch (IOException) { continue; } // Node can disappear between listing and open.
            if (probed == null || probed.Value.Vendor != 0x054c || probed.Value.Product is not (0x0ce6 or 0x0df2)) continue;
            // HID_ID bus type: 0003 = USB, 0005 = Bluetooth.
            HidTransport? transport = probed.Value.BusType == 5 ? HidTransport.Bluetooth
                : probed.Value.BusType == 3 ? HidTransport.Usb : (HidTransport?)null;
            if (transport == null) continue;
            // USB control reports are the 48-byte 0x31 output; Bluetooth needs
            // 78-byte framed control reports and 142-byte audio-haptics packets
            // (same minimum the Windows build requires for the BT route).
            int reportLength = transport == HidTransport.Bluetooth ? BluetoothHapticsProtocol.ReportLength : 48;
            found.Add(new Device(dev, probed.Value.Product, reportLength, transport.Value));
        }
        return found;
    }
    public Hid()
    {
        var paths = Find(); if (paths.Count != 1) throw new HidUnavailableException($"Expected one DualSense HID; found {paths.Count}");
        path = paths[0].Path; reportLength = paths[0].ReportLength; transport = paths[0].Transport;
        fd = open(path, 2 /* O_RDWR */);
        if (fd < 0) throw Errno();
        string transportName = transport == HidTransport.Bluetooth ? "Bluetooth" : "USB";
        Files.Log($"{transportName} controller: {paths[0].Model}; PID={paths[0].Product:x4}; output report={reportLength} bytes.");
    }
    public void Send(byte[] report)
    {
        // Control reports use the 78-byte 0x31 framing on Bluetooth; the
        // 142-byte reportLength only gates the audio-haptics route.
        report = transport == HidTransport.Bluetooth ? FrameBluetooth(report, 78, ref sequence) : PadReport(report, reportLength);
        WriteReport(report);
    }
    public bool SupportsBluetoothHaptics => transport == HidTransport.Bluetooth && reportLength >= BluetoothHapticsProtocol.ReportLength;
    public void SendBluetoothHapticsState()
    {
        if (!SupportsBluetoothHaptics) throw new InvalidDataException("Bluetooth haptics require a 142-byte output report collection");
        WriteReport(BluetoothHapticsProtocol.StateFrame(reportLength));
    }
    public void SendBluetoothHaptics(byte[] stereo8)
    {
        if (!SupportsBluetoothHaptics) throw new InvalidDataException("Bluetooth haptics require a 142-byte output report collection");
        WriteReport(BluetoothHapticsProtocol.Frame(stereo8, hapticsSequence, hapticsCounter, reportLength));
        hapticsSequence = (byte)((hapticsSequence + 1) & 0x0f);
        hapticsCounter++;
    }
    void WriteReport(byte[] report)
    {
        var pinned = GCHandle.Alloc(report, GCHandleType.Pinned);
        try
        {
            int count = write(fd, pinned.AddrOfPinnedObject(), report.Length);
            if (count < 0) throw Errno();
            if (count != report.Length) throw new Win32Exception(24, "DualSense HID write was incomplete");
        }
        finally { pinned.Free(); }
    }
    public static byte[] FrameBluetooth(byte[] report, int length, ref byte sequence)
    {
        if (report.Length != 48 || length < 78) throw new InvalidDataException("Unsupported Bluetooth report length");
        var framed = new byte[length]; framed[0] = 0x31; framed[1] = (byte)(sequence << 4); framed[2] = 0x10;
        Array.Copy(report, 1, framed, 3, 47);
        uint crc = 0xffffffff;
        static uint Step(uint value, byte b)
        {
            value ^= b;
            for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? (value >> 1) ^ 0xedb88320 : value >> 1;
            return value;
        }
        crc = Step(crc, 0xa2);
        for (int i = 0; i < 74; i++) crc = Step(crc, framed[i]);
        crc = ~crc;
        framed[74] = (byte)crc; framed[75] = (byte)(crc >> 8); framed[76] = (byte)(crc >> 16); framed[77] = (byte)(crc >> 24);
        sequence = (byte)((sequence + 1) & 0x0f);
        return framed;
    }
    public void Dispose()
    {
        if (fd >= 0) close(fd);
    }
}
