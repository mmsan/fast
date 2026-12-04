using System;
using System.Runtime.InteropServices;
using System.Collections.Generic;

public static class DeviceManagement
{
    // Constants for SetupDiGetClassDevs
    public const int DIGCF_PRESENT = 0x00000002;
    public const int DIGCF_ALLCLASSES = 0x00000004;
    public const int DIGCF_DEVICEINTERFACE = 0x00000010;

    // Device Property types
    public const int SPDRP_HARDWAREID = 0x00000001; // Hardware ID
    public const int SPDRP_DEVICEDESC = 0x00000000; // Device description
    public const int SPDRP_CLASS = 0x00000007; // Class name
    public const int SPDRP_CLASSGUID = 0x00000008; // Class GUID
    public const int SPDRP_SERVICE = 0x00000004; // Service name
    public const int SPDRP_FRIENDLYNAME = 0x0000000C; // Friendly name
    public const int SPDRP_LOCATION_PATHS = 0x00000022; // Device location paths
    public const int SPDRP_MFG = 0x0000000B; // Manufacturer

    // For CM_Enable_DevNode and CM_Disable_DevNode
    public const uint CM_DRP_DEVINST = 0x00000002;

    // DEVINST_PNP_ID for CM_Get_Device_ID
    public const int PNP_ID_LEN = 200; // A reasonable buffer size for device IDs

    // Device Node Status Constants (CM_Get_DevNode_Status)
    public const int DN_ROOT_ENUMERATED = 0x00000001;
    public const int DN_DRIVER_LOADED = 0x00000002;
    public const int DN_DEVICENAME_CHANGED = 0x00000004;
    public const int DN_PROBLEM = 0x00000004; // This is a bitwise flag shared with DN_DEVICENAME_CHANGED
    public const int DN_DISABLEABLE = 0x00000020;
    public const int DN_REMOVABLE = 0x00000040;
    public const int DN_HAS_PROBLEM = 0x00000400; // Device has a problem

    // Problem codes (CM_Get_DevNode_Status)
    public const int CM_PROB_NOT_CONFIGURED = 0x00000001;
    public const int CM_PROB_DEVINST_DOES_NOT_EXIST = 0x00000007;
    public const int CM_PROB_DISABLED = 0x0000001C; // Device is disabled.

    // Class GUID for USB devices (standard USB devices)
    public static Guid GUID_DEVCLASS_USB = new Guid("{36fc9e60-c465-11cf-8056-444553540000}");
    // Class GUID for USB Hubs
    public static Guid GUID_DEVCLASS_USBHUB = new Guid("{f18a0e88-c30c-11d0-8815-00a0c906beea}");
    // Class GUID for Ports (COM & LPT ports, not direct USB ports usually)
    public static Guid GUID_DEVCLASS_PORTS = new Guid("{4d36e978-e325-11ce-bfc1-08002be10318}");

    // Define SetupDi structures
    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst; // DEVINST handle
        public UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_PROPCHANGE_PARAMS
    {
        public SP_CLASSINSTALL_HEADER ClassInstallHeader;
        public uint StateChange;
        public uint Scope;
        public uint HwProfile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_CLASSINSTALL_HEADER
    {
        public uint cbSize;
        public uint InstallFunction;
    }

    // DI_FUNCTION constants
    public const int DIF_PROPERTYCHANGE = 0x00000012;

    // DICS_FLAG constants
    public const int DICS_ENABLE = 0x00000001; // Enable device
    public const int DICS_DISABLE = 0x00000002; // Disable device
    public const int DICS_REMOVE = 0x00000003; // Remove device
    public const int DICS_PROPCHANGE = 0x00000003; // For a property change
    public const int DICS_STOP = 0x00000004; // Stop device

    // DI_FLAGS_SCALABILITY flags
    public const int DI_REMOVEDEVICE_GLOBAL = 0x00000001; // Remove globally
    public const int DI_REMOVEDEVICE_CONFIGSPECIFIC = 0x00000002; // Remove for specific config

    // Scope for DICS_FLAG (DICS_FLAG_GLOBAL for system-wide change)
    public const int DICS_FLAG_GLOBAL = 0x00000001;

    // P/Invoke functions
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern IntPtr SetupDiGetClassDevs(
        ref Guid ClassGuid,
        string Enumerator,
        IntPtr hwndParent,
        int Flags
    );

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet,
        uint MemberIndex,
        ref SP_DEVINFO_DATA DeviceInfoData
    );

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    public static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        uint Property,
        out uint PropertyRegDataType,
        byte[] PropertyBuffer,
        uint PropertyBufferSize,
        out uint RequiredSize
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiSetClassInstallParams(
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData,
        ref SP_PROPCHANGE_PARAMS ClassInstallParams,
        uint ClassInstallParamsSize
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiCallClassInstaller(
        int InstallFunction,
        IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData
    );

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(
        IntPtr DeviceInfoSet
    );

    // CM Functions (Configuration Manager)
    [DllImport("Cfgmgr32.dll", SetLastError = true)]
    public static extern int CM_Get_Device_ID(
        uint DevInst,
        IntPtr Buffer,
        int BufferLen,
        int ulFlags
    );

    [DllImport("Cfgmgr32.dll", SetLastError = true)]
    public static extern int CM_Get_DevNode_Status(
        out uint pulStatus,
        out uint pulProblemNumber,
        uint DevInst,
        uint ulFlags
    );


    public static string GetDeviceProperty(IntPtr hDeviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint property)
    {
        uint PropertyRegDataType;
        uint RequiredSize;
        byte[] PropertyBuffer = null;

        // First call to get the required size
        SetupDiGetDeviceRegistryProperty(hDeviceInfoSet, ref deviceInfoData, property,
            out PropertyRegDataType, null, 0, out RequiredSize);

        if (RequiredSize > 0)
        {
            PropertyBuffer = new byte[RequiredSize];
            if (SetupDiGetDeviceRegistryProperty(hDeviceInfoSet, ref deviceInfoData, property,
                out PropertyRegDataType, PropertyBuffer, RequiredSize, out RequiredSize))
            {
                // For string properties, it's null-terminated, so create string from bytes excluding null
                return System.Text.Encoding.Unicode.GetString(PropertyBuffer, 0, (int)RequiredSize - 2);
            }
        }
        return null;
    }

    public static List<string> GetDeviceHardwareIds(IntPtr hDeviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData)
    {
        uint PropertyRegDataType;
        uint RequiredSize;
        byte[] PropertyBuffer = null;
        List<string> hardwareIds = new List<string>();

        // First call to get the required size
        SetupDiGetDeviceRegistryProperty(hDeviceInfoSet, ref deviceInfoData, SPDRP_HARDWAREID,
            out PropertyRegDataType, null, 0, out RequiredSize);

        if (RequiredSize > 0)
        {
            PropertyBuffer = new byte[RequiredSize];
            if (SetupDiGetDeviceRegistryProperty(hDeviceInfoSet, ref deviceInfoData, SPDRP_HARDWAREID,
                out PropertyRegDataType, PropertyBuffer, RequiredSize, out RequiredSize))
            {
                // Hardware IDs are returned as a multi-string (null-terminated strings, terminated by an empty string)
                string fullString = System.Text.Encoding.Unicode.GetString(PropertyBuffer, 0, (int)RequiredSize - 2); // Exclude final double null
                foreach (string id in fullString.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    hardwareIds.Add(id);
                }
            }
        }
        return hardwareIds;
    }

    public static string GetDeviceInstanceId(uint devInst)
    {
        IntPtr buffer = Marshal.AllocHGlobal(PNP_ID_LEN);
        try
        {
            int result = CM_Get_Device_ID(devInst, buffer, PNP_ID_LEN, 0);
            if (result == 0)
            {
                return Marshal.PtrToStringUni(buffer);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }


    /// <summary>
    /// Enables or disables a specific device.
    /// </summary>
    /// <param name="hDeviceInfoSet">Handle to the device info set.</param>
    /// <param name="deviceInfoData">SP_DEVINFO_DATA structure for the device.</param>
    /// <param name="enable">True to enable, false to disable.</param>
    /// <returns>True if successful, false otherwise.</returns>
    public static bool SetDeviceEnabled(IntPtr hDeviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, bool enable)
    {
        SP_PROPCHANGE_PARAMS propChangeParams = new SP_PROPCHANGE_PARAMS();
        propChangeParams.ClassInstallHeader.cbSize = (uint)Marshal.SizeOf(typeof(SP_CLASSINSTALL_HEADER));
        propChangeParams.ClassInstallHeader.InstallFunction = DIF_PROPERTYCHANGE;
        propChangeParams.StateChange = (uint)(enable ? DICS_ENABLE : DICS_DISABLE);
        propChangeParams.Scope = DICS_FLAG_GLOBAL;
        propChangeParams.HwProfile = 0; // Current hardware profile

        // Set the parameters for the class installer
        if (!SetupDiSetClassInstallParams(hDeviceInfoSet, ref deviceInfoData, ref propChangeParams, (uint)Marshal.SizeOf(typeof(SP_PROPCHANGE_PARAMS))))
        {
            Console.WriteLine($"Error setting install params: {Marshal.GetLastWin32Error()}");
            return false;
        }

        // Call the class installer to perform the action
        if (!SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, hDeviceInfoSet, ref deviceInfoData))
        {
            Console.WriteLine($"Error calling class installer: {Marshal.GetLastWin32Error()}");
            return false;
        }

        return true;
    }
}