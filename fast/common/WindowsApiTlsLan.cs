using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace fast {
  // Windows alone classifies the active connection. IP ranges and adapter names carry no trust.
  internal sealed class ApiTlsLanRoute {
    internal readonly Guid Adapter, Network;
    internal readonly IPAddress Address;
    internal readonly int Priority;

    /// <summary>Captures the identity of one eligible listener route.</summary>
    internal ApiTlsLanRoute(Guid adapter, Guid network, IPAddress address, int priority) {
      Adapter = adapter; Network = network; Address = address; Priority = priority;
    }

    /// <summary>Checks that the Windows profile and the exact address owner are unchanged.</summary>
    internal bool Matches(ApiTlsLanRoute other) {
      return Adapter == other.Adapter && Network == other.Network && Address.Equals(other.Address) && Priority == other.Priority;
    }

    /// <summary>Keeps a proven live route, then prefers the legacy adapter, then Ethernet over Wi-Fi.</summary>
    internal static ApiTlsLanRoute Select(ApiTlsLanRoute[] routes, ApiTlsLanRoute current, Guid preferredAdapter) {
      if (current != null) {
        if (routes.Any(current.Matches)) return current;
        var sameNetwork = routes.Where(route => route.Adapter == current.Adapter && route.Network == current.Network).ToArray();
        if (sameNetwork.Length != 0) return sameNetwork.Length == 1 ? sameNetwork[0] : null;
      }
      var preferred = routes.Where(route => route.Adapter == preferredAdapter).ToArray();
      if (preferred.Length != 0) return preferred.Length == 1 ? preferred[0] : null;
      var best = routes.GroupBy(route => route.Priority).OrderBy(group => group.Key).FirstOrDefault()?.ToArray();
      return best?.Length == 1 ? best[0] : null;
    }
  }

  internal static class WindowsApiTlsLan {
    private const int IPv4Connected = 0x70; // NLM_CONNECTIVITY_IPV4_SUBNET | LOCALNETWORK | INTERNET

    /// <summary>Returns routes with one connected Windows network, a physical LAN interface and unambiguous IPv4 ownership.</summary>
    internal static ApiTlsLanRoute[] ReadRoutes() {
      var interfaces = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
        .Select(n => new { Interface = n, Addresses = n.GetIPProperties().UnicastAddresses
          .Where(a => IsLanIPv4(a.Address)).ToArray() }).ToArray();
      var owners = interfaces.SelectMany(n => n.Addresses.Select(a => a.Address)).ToLookup(a => a);
      if (!HasStrongIPv4Receive()) return Array.Empty<ApiTlsLanRoute>();
      var profiles = ReadProfiles();
      var routes = new List<ApiTlsLanRoute>();
      foreach (var item in interfaces) {
        var nic = item.Interface;
        if (!Guid.TryParse(nic.Id, out var adapter) || !profiles.TryGetValue(adapter, out var profile) || profile == Guid.Empty)
          continue;
        var ipv4 = nic.GetIPProperties().GetIPv4Properties();
        if (ipv4 == null || ipv4.Index <= 0) continue;
        var priority = PhysicalLanPriority(adapter, (uint)ipv4.Index);
        if (priority < 0) continue;
        foreach (var address in item.Addresses) {
          if (address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred &&
              owners[address.Address].Count() == 1)
            routes.Add(new ApiTlsLanRoute(adapter, profile, address.Address, priority));
        }
      }
      return routes.ToArray();
    }

    /// <summary>Accepts usable IPv4 unicast addresses, including those outside RFC 1918 ranges.</summary>
    private static bool IsLanIPv4(IPAddress address) {
      if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address)) return false;
      var bytes = address.GetAddressBytes();
      return bytes[0] > 0 && bytes[0] < 224 && !(bytes[0] == 169 && bytes[1] == 254);
    }

    /// <summary>Correlates NLM connections with their own adapter GUID and rejects duplicate connected profiles.</summary>
    private static Dictionary<Guid, Guid> ReadProfiles() {
      var manager = (INetworkListManager)Activator.CreateInstance(Type.GetTypeFromCLSID(
        new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"), true));
      try {
        var connections = manager.GetNetworkConnections();
        try {
          var result = new Dictionary<Guid, Guid>();
          for (int i = 0; i < 512; i++) {
            int status = connections.Next(1, out var connection, out var fetched);
            if (status == 1 && fetched == 0 && connection == null) return result;
            if (status != 0 || fetched != 1 || connection == null)
              throw new InvalidOperationException("API_TLS_NLM_ENUMERATION_FAILED");
            try {
              if (connection.IsConnected() == 0) continue;
              connection.GetAdapterId(out var adapter);
              if (adapter == Guid.Empty) throw new InvalidOperationException("API_TLS_NLM_ADAPTER_UNKNOWN");
              if (result.ContainsKey(adapter)) { result[adapter] = Guid.Empty; continue; }
              result.Add(adapter, Guid.Empty);
              connection.GetConnectivity(out var connectivity);
              if ((connectivity & IPv4Connected) == 0) continue;
              var network = connection.GetNetwork();
              try {
                network.GetNetworkId(out var id);
                result[adapter] = id;
              } finally { Marshal.ReleaseComObject(network); }
            } finally { Marshal.ReleaseComObject(connection); }
          }
          throw new InvalidOperationException("API_TLS_NLM_ENUMERATION_LIMIT");
        } finally { Marshal.ReleaseComObject(connections); }
      } finally { Marshal.ReleaseComObject(manager); }
    }

    /// <summary>Requires a hardware connector, a connected non-tunnel unfiltered interface and a known LAN physical medium.</summary>
    private static int PhysicalLanPriority(Guid adapter, uint index) {
      var row = new MibIfRow2 { Index = index };
      if (GetIfEntry2(ref row) != 0 || row.Index != index || row.InterfaceGuid != adapter ||
          row.TunnelType != 0 || row.OperStatus != 1 || row.AdminStatus != 1 || row.MediaConnectState != 1 ||
          row.StatusFlags != 0x05) return -1; // HardwareInterface | ConnectorPresent
      if (row.Type == 6 && row.PhysicalMedium == 14) return 0; // Ethernet / NdisPhysicalMedium802_3
      if (row.Type == 71 && (row.PhysicalMedium == 1 || row.PhysicalMedium == 9)) return 1; // IEEE 802.11
      return -1;
    }

    /// <summary>Rejects weak-host receive, which can accept a selected address through another interface.</summary>
    private static bool HasStrongIPv4Receive() {
      if (GetIpInterfaceTable((ushort)AddressFamily.InterNetwork, out var table) != 0 || table == IntPtr.Zero)
        return false;
      try {
        var count = Marshal.ReadInt32(table);
        if (count < 1 || count > 1024) return false;
        var offset = Marshal.OffsetOf<MibIpInterfaceTable>(nameof(MibIpInterfaceTable.FirstRow)).ToInt32();
        var step = Marshal.SizeOf<MibIpInterfaceRow>();
        for (int i = 0; i < count; i++) {
          var row = Marshal.PtrToStructure<MibIpInterfaceRow>(IntPtr.Add(table, offset + i * step));
          if (row.Family != (ushort)AddressFamily.InterNetwork || row.WeakHostReceive != 0) return false;
        }
        return true;
      } finally { FreeMibTable(table); }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIfEntry2(ref MibIfRow2 row);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceTable(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr table);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpInterfaceTable {
      internal uint Count;
      internal MibIpInterfaceRow FirstRow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MibIpInterfaceRow {
      internal ushort Family;
      internal ulong Luid;
      internal uint InterfaceIndex, MaxReassemblySize;
      internal ulong InterfaceIdentifier;
      internal uint MinRouterAdvertisementInterval, MaxRouterAdvertisementInterval;
      internal byte AdvertisingEnabled, ForwardingEnabled, WeakHostSend, WeakHostReceive, UseAutomaticMetric;
      internal byte UseNeighborUnreachabilityDetection, ManagedAddressConfigurationSupported;
      internal byte OtherStatefulConfigurationSupported, AdvertiseDefaultRoute;
      internal uint RouterDiscoveryBehavior, DadTransmits, BaseReachableTime, RetransmitTime, PathMtuDiscoveryTimeout;
      internal uint LinkLocalAddressBehavior, LinkLocalAddressTimeout;
      internal fixed uint ZoneIndices[16];
      internal uint SitePrefixLength, Metric, NlMtu;
      internal byte Connected, SupportsWakeUpPatterns, SupportsNeighborDiscovery, SupportsRouterDiscovery;
      internal uint ReachableTime;
      internal byte TransmitOffload, ReceiveOffload, DisableDefaultRoutes;
    }


    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct MibIfRow2 {
      internal ulong Luid;
      internal uint Index;
      internal Guid InterfaceGuid;
      internal fixed char Alias[257];
      internal fixed char Description[257];
      internal uint PhysicalAddressLength;
      internal fixed byte PhysicalAddress[32];
      internal fixed byte PermanentPhysicalAddress[32];
      internal uint Mtu, Type, TunnelType, MediaType, PhysicalMedium, AccessType, DirectionType;
      internal byte StatusFlags;
      internal uint OperStatus, AdminStatus, MediaConnectState;
      internal Guid NetworkGuid;
      internal uint ConnectionType;
      internal fixed ulong Counters[20]; // Link speeds and interface statistics, through OutQLen.
    }

    // The unused slots preserve the documented netlistmgr.h dual-interface vtable.
    [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkListManager {
      void UnusedGetNetworks();
      void UnusedGetNetwork();
      [return: MarshalAs(UnmanagedType.Interface)] IEnumNetworkConnections GetNetworkConnections();
    }

    [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IEnumNetworkConnections {
      void UnusedNewEnum();
      [PreserveSig] int Next(uint count, [MarshalAs(UnmanagedType.Interface)] out INetworkConnection connection, out uint fetched);
    }

    [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetworkConnection {
      [return: MarshalAs(UnmanagedType.Interface)] INetwork GetNetwork();
      void UnusedIsConnectedToInternet();
      short IsConnected(); // VARIANT_BOOL
      void GetConnectivity(out int connectivity);
      void UnusedGetConnectionId();
      void GetAdapterId(out Guid id);
    }

    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork {
      void UnusedGetName();
      void UnusedSetName();
      void UnusedGetDescription();
      void UnusedSetDescription();
      void GetNetworkId(out Guid id);
      void UnusedGetDomainType();
      void UnusedGetNetworkConnections();
      void UnusedGetTimeCreatedAndConnected();
      void UnusedIsConnectedToInternet();
      void UnusedIsConnected();
      void UnusedGetConnectivity();
    }
  }
}
