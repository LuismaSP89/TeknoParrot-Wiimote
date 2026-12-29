using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TPWiimote.Bt;

/// <summary>Un dispositivo USB presente, con las rutas por las que se puede abrir.</summary>
public sealed class UsbCandidate
{
    public string InstanceId = "";
    public ushort Vid, Pid;
    public string Service = "";
    public List<string> Paths = new();
    public string[] CompatibleIds = Array.Empty<string>();

    /// <summary>
    /// Lo que Windows anotó al enchufarlo: true si se declara Bluetooth (clase E0), false si declara otra
    /// cosa, null si no se sabe. Sirve para no abrir siquiera dispositivos WinUSB que no tienen nada que
    /// ver (controladores de luces, mandos, programadores...).
    /// </summary>
    public bool? LooksBluetooth => CompatibleIds.Length == 0 ? null
        : CompatibleIds.Any(c => c.Contains("Class_E0", StringComparison.OrdinalIgnoreCase));
    public bool IsWinUsb => string.Equals(Service, "WinUSB", StringComparison.OrdinalIgnoreCase);
    public string Id => Vid.ToString("x4", CultureInfo.InvariantCulture) + ":" + Pid.ToString("x4", CultureInfo.InvariantCulture);
}

public struct UsbPipe
{
    public byte Id;
    public int Type; // 2 = bulk, 3 = interrupt
    public ushort MaxPacket;
}

/// <summary>
/// Acceso directo a un dispositivo con el driver WinUSB (el que Zadig instala para el passthrough de
/// Dolphin y Cemu), sin libusb: solo winusb.dll, que viene con Windows.
/// </summary>
public sealed class WinUsbDevice : IDisposable
{
    private static readonly Guid UsbDeviceInterface = new("A5DCBF10-6530-11D2-901F-00C04FB951ED");
    private SafeFileHandle? _file;
    private IntPtr _usb;

    public byte DeviceClass, DeviceSubClass, DeviceProtocol;
    public byte InterfaceNumber, InterfaceClass, InterfaceSubClass, InterfaceProtocol;
    public List<UsbPipe> Pipes = new();

    public static List<UsbCandidate> Enumerate()
    {
        var result = new List<UsbCandidate>();
        const uint flags = 0x1 | 0x100; // filtrar por enumerador, solo presentes
        if (CM_Get_Device_ID_List_SizeW(out var length, "USB", flags) != 0 || length == 0) return result;
        var buffer = new char[length];
        if (CM_Get_Device_ID_ListW("USB", buffer, length, flags) != 0) return result;
        foreach (var id in SplitMultiString(buffer))
        {
            var match = Regex.Match(id, @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            var candidate = new UsbCandidate
            {
                InstanceId = id,
                Vid = ushort.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                Pid = ushort.Parse(match.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
            };
            var guids = new List<Guid>();
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + id);
                candidate.Service = key?.GetValue("Service") as string ?? "";
                if (key?.GetValue("CompatibleIDs") is string[] compatible) candidate.CompatibleIds = compatible;
                using var parameters = key?.OpenSubKey("Device Parameters");
                if (parameters?.GetValue("DeviceInterfaceGUIDs") is string[] many)
                    foreach (var g in many) if (Guid.TryParse(g, out var guid)) guids.Add(guid);
                if (parameters?.GetValue("DeviceInterfaceGUID") is string one && Guid.TryParse(one, out var single)) guids.Add(single);
            }
            catch { }
            guids.Add(UsbDeviceInterface);
            foreach (var guid in guids)
            {
                var g = guid;
                if (CM_Get_Device_Interface_List_SizeW(out var size, ref g, id, 0) != 0 || size <= 1) continue;
                var paths = new char[size];
                if (CM_Get_Device_Interface_ListW(ref g, id, paths, size, 0) != 0) continue;
                foreach (var path in SplitMultiString(paths))
                    if (!candidate.Paths.Contains(path, StringComparer.OrdinalIgnoreCase)) candidate.Paths.Add(path);
            }
            result.Add(candidate);
        }
        return result;
    }

    private static IEnumerable<string> SplitMultiString(char[] buffer)
    {
        int start = 0;
        for (int i = 0; i < buffer.Length; i++)
        {
            if (buffer[i] != '\0') continue;
            if (i > start) yield return new string(buffer, start, i - start);
            start = i + 1;
        }
    }

    public static WinUsbDevice? Open(UsbCandidate candidate, out string error)
    {
        error = "sin rutas de acceso";
        foreach (var path in candidate.Paths)
        {
            var file = CreateFileW(path, 0x80000000 | 0x40000000, 3, IntPtr.Zero, 3, 0x40000000 | 0x80, IntPtr.Zero);
            if (file.IsInvalid)
            {
                error = "no se puede abrir (" + new Win32Exception(Marshal.GetLastWin32Error()).Message.Trim() + ")";
                file.Dispose();
                continue;
            }
            if (!WinUsb_Initialize(file, out var usb))
            {
                error = "WinUSB no lo acepta (" + new Win32Exception(Marshal.GetLastWin32Error()).Message.Trim() + ")";
                file.Dispose();
                continue;
            }
            var device = new WinUsbDevice { _file = file, _usb = usb };
            if (!device.ReadDescriptors())
            {
                error = "no se pueden leer sus descriptores";
                device.Dispose();
                continue;
            }
            error = "";
            return device;
        }
        return null;
    }

    private bool ReadDescriptors()
    {
        var descriptor = new byte[18];
        if (!WinUsb_GetDescriptor(_usb, 1, 0, 0, descriptor, 18, out var read) || read < 8) return false;
        DeviceClass = descriptor[4]; DeviceSubClass = descriptor[5]; DeviceProtocol = descriptor[6];
        if (!WinUsb_QueryInterfaceSettings(_usb, 0, out var iface)) return false;
        InterfaceNumber = iface.bInterfaceNumber;
        InterfaceClass = iface.bInterfaceClass; InterfaceSubClass = iface.bInterfaceSubClass; InterfaceProtocol = iface.bInterfaceProtocol;
        for (byte i = 0; i < iface.bNumEndpoints; i++)
        {
            if (!WinUsb_QueryPipe(_usb, 0, i, out var pipe)) return false;
            Pipes.Add(new UsbPipe { Id = pipe.PipeId, Type = pipe.PipeType, MaxPacket = pipe.MaximumPacketSize });
        }
        return true;
    }

    /// <summary>¿Es un adaptador Bluetooth clásico estándar (clase e0/01/01) en su interfaz 0?</summary>
    public bool IsBluetoothHci
    {
        get
        {
            bool deviceHci = DeviceClass == 0xe0 && DeviceSubClass == 1 && DeviceProtocol == 1;
            bool interfaceHci = InterfaceClass == 0xe0 && InterfaceSubClass == 1 && InterfaceProtocol == 1;
            return InterfaceNumber == 0 && (interfaceHci || (deviceHci && InterfaceClass == 0));
        }
    }

    public void SetTimeout(byte pipe, uint milliseconds)
    {
        WinUsb_SetPipePolicy(_usb, pipe, 3, 4, ref milliseconds);
    }

    public bool ControlOut(byte requestType, byte request, byte[] data, int length, out int error)
    {
        var setup = new SetupPacket { RequestType = requestType, Request = request, Value = 0, Index = 0, Length = (ushort)length };
        bool ok = WinUsb_ControlTransfer(_usb, setup, data, (uint)length, out var sent, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok && sent == length;
    }

    /// <summary>Lectura bloqueante. Devuelve los bytes leídos o -1 (error en <paramref name="error"/>).</summary>
    public int Read(byte pipe, byte[] buffer, int length, out int error)
    {
        bool ok = WinUsb_ReadPipe(_usb, pipe, buffer, (uint)length, out var read, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok ? (int)read : -1;
    }

    public bool Write(byte pipe, byte[] data, int length, out int error)
    {
        bool ok = WinUsb_WritePipe(_usb, pipe, data, (uint)length, out var sent, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok && sent == length;
    }

    public void Abort(byte pipe)
    {
        if (_usb != IntPtr.Zero) WinUsb_AbortPipe(_usb, pipe);
    }

    public void Dispose()
    {
        if (_usb != IntPtr.Zero) { WinUsb_Free(_usb); _usb = IntPtr.Zero; }
        _file?.Dispose();
        _file = null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SetupPacket
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceDescriptor
    {
        public byte bLength, bDescriptorType, bInterfaceNumber, bAlternateSetting, bNumEndpoints;
        public byte bInterfaceClass, bInterfaceSubClass, bInterfaceProtocol, iInterface;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PipeInformation
    {
        public int PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClass, string deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string deviceId, [Out] char[] buffer, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_Initialize(SafeFileHandle device, out IntPtr handle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_Free(IntPtr handle);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_GetDescriptor(IntPtr handle, byte type, byte index, ushort language, [Out] byte[] buffer, uint length, out uint transferred);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_QueryInterfaceSettings(IntPtr handle, byte alternate, out InterfaceDescriptor descriptor);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_QueryPipe(IntPtr handle, byte alternate, byte index, out PipeInformation information);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_SetPipePolicy(IntPtr handle, byte pipe, uint policy, uint length, ref uint value);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_ControlTransfer(IntPtr handle, SetupPacket setup, [In] byte[] buffer, uint length, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_ReadPipe(IntPtr handle, byte pipe, [Out] byte[] buffer, uint length, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_WritePipe(IntPtr handle, byte pipe, [In] byte[] buffer, uint length, out uint transferred, IntPtr overlapped);

    [DllImport("winusb.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinUsb_AbortPipe(IntPtr handle, byte pipe);
}
