using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace fast {
  /// <summary>Accesses only the inventory GATT service exposed by Windows for an OS-paired BLE peripheral.</summary>
  internal sealed class DeviceBluetooth : IDeviceChannel {
    private static readonly Guid Service = new Guid("af477bf0-f744-4a99-a88b-3d8dcae40801");
    private static readonly Guid Request = new Guid("af477bf0-f744-4a99-a88b-3d8dcae40802");
    private static readonly Guid Reply = new Guid("af477bf0-f744-4a99-a88b-3d8dcae40803");
    private readonly SafeFileHandle handle;
    private Characteristic request, reply;

    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData {
      internal int Size;
      internal Guid Class;
      internal int Flags;
      internal UIntPtr Reserved;
    }

    // BTH_LE_GATT_CHARACTERISTIC in bthledef.h; only 128-bit UUIDs can be selected.
    [StructLayout(LayoutKind.Explicit, Size = 36)]
    private struct Characteristic {
      [FieldOffset(4)] internal byte ShortUuid;
      [FieldOffset(8)] internal Guid Uuid;
      [FieldOffset(29)] internal byte Readable;
      [FieldOffset(30)] internal byte Writable;
    }

    /// <summary>Enumerate present service interfaces without scanning, pairing, or opening unrelated devices.</summary>
    internal static void Scan(Action<DeviceLink> found, CancellationToken cancellation) {
      var service = Service;
      var set = SetupDiGetClassDevsW(ref service, null, IntPtr.Zero, 0x12);
      if (set == new IntPtr(-1)) return;
      try {
        var data = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
        for (uint i = 0; i < 32 && SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref service, i, ref data); i++) {
          cancellation.ThrowIfCancellationRequested();
          var bytes = new byte[4096];
          bytes[0] = (byte)(IntPtr.Size == 8 ? 8 : 6);
          if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, bytes, bytes.Length, out var length, IntPtr.Zero) ||
              length <= 6 || length > bytes.Length || length % 2 != 0) continue;
          string path = System.Text.Encoding.Unicode.GetString(bytes, 4, length - 4).TrimEnd('\0');
          if (!path.StartsWith(@"\\?\BTHLEDEVICE#", StringComparison.OrdinalIgnoreCase) || path.Contains("\0")) continue;
          found(new DeviceLink("BLE", 4, path, null, _ => new DeviceBluetooth(path)));
        }
      } finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>Validate the exact writable and readable characteristics on the requested service interface.</summary>
    private DeviceBluetooth(string path) {
      handle = CreateFileW(path, 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
      try {
        if (handle.IsInvalid) throw new IOException();
        var items = new Characteristic[16];
        if (BluetoothGATTGetCharacteristics(handle, IntPtr.Zero, (ushort)items.Length, items, out var count, 0) != 0 ||
            count > items.Length) throw new IOException();
        request = items.Take(count).Single(x => x.ShortUuid == 0 && x.Uuid == Request && x.Writable != 0);
        reply = items.Take(count).Single(x => x.ShortUuid == 0 && x.Uuid == Reply && x.Readable != 0);
      } catch { handle.Dispose(); throw; }
    }

    /// <summary>Write with response once, then read the matching current value, bypassing the OS value cache.</summary>
    public byte[] Exchange(byte[] payload, CancellationToken cancellation) {
      var input = new byte[4 + payload.Length];
      Buffer.BlockCopy(BitConverter.GetBytes(payload.Length), 0, input, 0, 4);
      Buffer.BlockCopy(payload, 0, input, 4, payload.Length);
      cancellation.ThrowIfCancellationRequested();
      const uint encrypted = 1, readFromDevice = 4;
      if (BluetoothGATTSetCharacteristicValue(handle, ref request, input, 0, encrypted) != 0)
        throw new IOException();
      cancellation.ThrowIfCancellationRequested();
      var output = new byte[4 + DeviceProtocol.MaxFrame];
      if (BluetoothGATTGetCharacteristicValue(handle, ref reply, (uint)output.Length, output, out var actual,
          encrypted | readFromDevice) != 0 || actual < 4 || actual > output.Length) throw new IOException();
      int length = BitConverter.ToInt32(output, 0);
      if (length <= 0 || length > actual - 4) throw new InvalidDataException();
      return output.Skip(4).Take(length).ToArray();
    }

    /// <summary>Release the service handle after one transaction.</summary>
    public void Dispose() {
      handle.Dispose();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid, string enumerator, IntPtr owner, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid guid, uint index, ref InterfaceData data);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", ExactSpelling = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData data, [In, Out] byte[] detail,
      int size, out int required, IntPtr device);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
      uint disposition, uint flags, IntPtr template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("BluetoothApis.dll")]
    private static extern int BluetoothGATTGetCharacteristics(SafeFileHandle device, IntPtr service, ushort capacity,
      [Out] Characteristic[] items, out ushort count, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("BluetoothApis.dll")]
    private static extern int BluetoothGATTSetCharacteristicValue(SafeFileHandle device, ref Characteristic characteristic,
      byte[] data, ulong reliableWrite, uint flags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("BluetoothApis.dll")]
    private static extern int BluetoothGATTGetCharacteristicValue(SafeFileHandle device, ref Characteristic characteristic,
      uint size, [Out] byte[] data, out ushort count, uint flags);
  }
}
