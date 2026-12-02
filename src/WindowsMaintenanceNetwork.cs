using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

namespace SeccFirmwarePackager
{
    internal sealed class WindowsMaintenanceNetwork : IMaintenanceNetworkSystem
    {
        private const int ErrorNotFound = 1168;
        private const int ErrorAlreadyExists = 5010;
        private const int ErrorCancelled = 1223;
        private const int DadDisabled = 20001;
        private const int NotConnected = 20002;
        private const int AddressConflict = 20003;
        private const ushort AfInet = 2;
        private const int IpUnicastIf = 31;
        private const uint PreferredLifetime = 31536000;

        // Native layouts from netioapi.h. The app is built as x64.
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct InterfaceRow
        {
            public ulong Luid;
            public int Index;
            public Guid Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Alias;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)] public string Description;
            public uint PhysicalAddressLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PhysicalAddress;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] PermanentAddress;
            public uint Mtu, Type, TunnelType, MediaType, PhysicalMediumType, AccessType, DirectionType;
            public byte StatusFlags;
            public uint OperStatus, AdminStatus, MediaConnectState;
            public Guid NetworkGuid;
            public uint ConnectionType;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 20)] public ulong[] Statistics;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IpInterfaceRow
        {
            public ushort Family;
            public ulong Luid;
            public uint Index, MaxReassemblySize;
            public ulong InterfaceIdentifier;
            public uint MinRouterAdvertisementInterval, MaxRouterAdvertisementInterval;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 9)] public byte[] Options;
            public uint RouterDiscoveryBehavior, DadTransmits, BaseReachableTime, RetransmitTime;
            public uint PathMtuDiscoveryTimeout, LinkLocalAddressBehavior, LinkLocalAddressTimeout;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public uint[] ZoneIndices;
            public uint SitePrefixLength, Metric, NlMtu;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public byte[] Capabilities;
            public uint ReachableTime;
            public byte TransmitOffload, ReceiveOffload, DisableDefaultRoutes;
        }

        [StructLayout(LayoutKind.Explicit, Size = 28)]
        private struct SocketAddress
        {
            [FieldOffset(0)] public ushort Family;
            [FieldOffset(4)] public uint Ipv4;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicastRow
        {
            public SocketAddress Address;
            public ulong Luid;
            public uint Index;
            public int PrefixOrigin, SuffixOrigin;
            public uint ValidLifetime, PreferredLifetime;
            public byte PrefixLength, SkipAsSource;
            public DuplicateAddressDetectionState DadState;
            public uint ScopeId;
            public long CreationTimeStamp;
        }

        [DllImport("iphlpapi.dll")] private static extern int ConvertInterfaceGuidToLuid(ref Guid id, out ulong luid);
        [DllImport("iphlpapi.dll")] private static extern int GetIfEntry2(ref InterfaceRow row);
        [DllImport("iphlpapi.dll")] private static extern int GetIpInterfaceEntry(ref IpInterfaceRow row);
        [DllImport("iphlpapi.dll")] private static extern void InitializeUnicastIpAddressEntry(out UnicastRow row);
        [DllImport("iphlpapi.dll")] private static extern int GetUnicastIpAddressEntry(ref UnicastRow row);
        [DllImport("iphlpapi.dll")] private static extern int CreateUnicastIpAddressEntry(ref UnicastRow row);
        [DllImport("iphlpapi.dll")] private static extern int DeleteUnicastIpAddressEntry(ref UnicastRow row);

        private static bool TryConnectedEthernet(Guid id, out InterfaceRow row)
        {
            ulong luid;
            row = new InterfaceRow();
            if (ConvertInterfaceGuidToLuid(ref id, out luid) != 0) return false;
            row.Luid = luid;
            const byte hardwareAndConnector = 0x05;
            return GetIfEntry2(ref row) == 0 && row.Id == id && row.Type == 6 &&
                (row.PhysicalMediumType == 14 || (row.PhysicalMediumType == 0 && row.MediaType == 0)) &&
                (row.StatusFlags & hardwareAndConnector) == hardwareAndConnector &&
                row.MediaConnectState == 1 && row.OperStatus == 1;
        }

        private static InterfaceRow RequireConnectedEthernet(Guid id)
        {
            InterfaceRow row;
            if (!TryConnectedEthernet(id, out row))
                throw new InvalidOperationException("所选实体有线网卡已断开，请重新接线后再试。");
            return row;
        }

        public IList<MaintenanceAdapter> ConnectedAdapters()
        {
            List<MaintenanceAdapter> adapters = new List<MaintenanceAdapter>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid id;
                InterfaceRow row;
                if (nic.Supports(NetworkInterfaceComponent.IPv4) && Guid.TryParse(nic.Id, out id) &&
                    TryConnectedEthernet(id, out row))
                    adapters.Add(new MaintenanceAdapter(id, row.Alias + "（" + row.Description + "）"));
            }
            return adapters.OrderBy(adapter => adapter.Name).ToList();
        }

        public Ipv4Configuration ReadConfiguration(Guid adapter)
        {
            InterfaceRow row = RequireConnectedEthernet(adapter);
            NetworkInterface nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item =>
            {
                Guid id;
                return Guid.TryParse(item.Id, out id) && id == row.Id;
            });
            if (nic == null) throw new InvalidOperationException("无法读取所选网卡的 IPv4 配置。");

            IPInterfaceProperties properties = nic.GetIPProperties();
            UnicastIPAddressInformation[] ipv4 = properties.UnicastAddresses
                .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
            return new Ipv4Configuration
            {
                Dhcp = properties.GetIPv4Properties().IsDhcpEnabled,
                StaticAddresses = ipv4.Where(item => item.PrefixOrigin == PrefixOrigin.Manual)
                    .Select(item => item.Address + "/" + item.IPv4Mask).ToArray(),
                Gateways = properties.GatewayAddresses.Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(item => item.Address.ToString()).ToArray(),
                Sources = ipv4.Where(item => item.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                    .OrderByDescending(item => item.Address.GetAddressBytes().Take(3)
                        .SequenceEqual(MaintenanceNetwork.DeviceAddress.GetAddressBytes().Take(3)))
                    .Select(item => item.Address).ToArray()
            };
        }

        public bool AddressInUseElsewhere(Guid adapter)
        {
            InterfaceRow selected = RequireConnectedEthernet(adapter);
            return NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
            {
                Guid id;
                return (!Guid.TryParse(nic.Id, out id) || id != selected.Id) &&
                    nic.GetIPProperties().UnicastAddresses.Any(item => MaintenanceNetwork.TemporaryAddress.Equals(item.Address));
            });
        }

        private static UnicastRow AddressRow(ulong luid, IPAddress address)
        {
            UnicastRow row;
            InitializeUnicastIpAddressEntry(out row);
            row.Luid = luid;
            row.Address.Family = AfInet;
            row.Address.Ipv4 = BitConverter.ToUInt32(address.GetAddressBytes(), 0);
            return row;
        }

        private static MaintenanceAddressState ReadAddress(ulong luid, uint marker, out UnicastRow row)
        {
            row = AddressRow(luid, MaintenanceNetwork.TemporaryAddress);
            int error = GetUnicastIpAddressEntry(ref row);
            if (error == ErrorNotFound) return MaintenanceAddressState.Absent;
            if (error != 0) throw new Win32Exception(error);

            // Both countdowns run from the same creation event. Their difference
            // identifies our addition even after process exit between add and verify.
            if (marker == 0 || row.PrefixLength != MaintenanceNetwork.PrefixLength ||
                row.PrefixOrigin != (int)PrefixOrigin.Manual || row.SkipAsSource != 1 ||
                row.ValidLifetime - row.PreferredLifetime != marker)
                return MaintenanceAddressState.OtherOwner;

            switch (row.DadState)
            {
                case DuplicateAddressDetectionState.Preferred: return MaintenanceAddressState.Preferred;
                case DuplicateAddressDetectionState.Tentative: return MaintenanceAddressState.Tentative;
                case DuplicateAddressDetectionState.Duplicate: return MaintenanceAddressState.Duplicate;
                default: return MaintenanceAddressState.Unavailable;
            }
        }

        public MaintenanceAddressState ReadMaintenanceAddress(Guid adapter, uint marker)
        {
            InterfaceRow selected = RequireConnectedEthernet(adapter);
            UnicastRow row;
            return ReadAddress(selected.Luid, marker, out row);
        }

        public bool Probe(Guid adapter, IPAddress source)
        {
            try
            {
                using (Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                {
                    IAsyncResult attempt = BeginConnect(socket, adapter, source,
                        new IPEndPoint(MaintenanceNetwork.DeviceAddress, MaintenanceNetwork.DevicePort));
                    using (WaitHandle completed = attempt.AsyncWaitHandle)
                    {
                        if (!completed.WaitOne(2000)) return false;
                        socket.EndConnect(attempt);
                    }
                    return true;
                }
            }
            catch (SocketException) { return false; }
        }

        public IAsyncResult BeginConnect(Socket socket, Guid adapter, IPAddress source, IPEndPoint device)
        {
            Bind(socket, adapter, source);
            return socket.BeginConnect(device, null, null);
        }

        internal void Bind(Socket socket, Guid adapter, IPAddress source)
        {
            InterfaceRow selected;
            if (!TryConnectedEthernet(adapter, out selected))
                throw new SocketException((int)SocketError.NetworkDown);
            UnicastRow row = AddressRow(selected.Luid, source);
            if (GetUnicastIpAddressEntry(ref row) != 0 || row.DadState != DuplicateAddressDetectionState.Preferred)
                throw new SocketException((int)SocketError.AddressNotAvailable);
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastIf, IPAddress.HostToNetworkOrder(selected.Index));
            socket.Bind(new IPEndPoint(source, 0));
        }

        public void AddAddress(Guid adapter, uint marker) { ChangeAddress(true, adapter, marker); }
        public void RemoveAddress(Guid adapter, uint marker)
        {
            using (Mutex gate = EnterNativeGate(adapter))
            {
                try
                {
                    MaintenanceAddressState state = ReadMaintenanceAddress(adapter, marker);
                    if (state == MaintenanceAddressState.Absent || state == MaintenanceAddressState.OtherOwner) return;
                }
                finally { gate.ReleaseMutex(); }
            }
            ChangeAddress(false, adapter, marker);
        }

        private static void ChangeAddress(bool add, Guid adapter, uint marker)
        {
            int error;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                bool administrator = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                if (administrator) error = ChangeWithGate(add, adapter, marker, null);
                else
                {
                    try
                    {
                        string caller;
                        using (Process current = Process.GetCurrentProcess())
                            caller = current.Id.ToString(CultureInfo.InvariantCulture) + " " +
                                current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
                        ProcessStartInfo start = new ProcessStartInfo
                        {
                            FileName = System.Reflection.Assembly.GetExecutingAssembly().Location,
                            Arguments = "--maintenance-ip " + (add ? "add " : "remove ") + adapter.ToString("N") + " " +
                                marker.ToString(CultureInfo.InvariantCulture) + " " + caller,
                            UseShellExecute = true,
                            Verb = "runas"
                        };
                        using (Process process = Process.Start(start))
                        {
                            if (process == null) throw new InvalidOperationException("无法启动 Windows 管理员操作。");
                            process.WaitForExit();
                            error = process.ExitCode;
                        }
                    }
                    catch (Win32Exception ex)
                    {
                        if (ex.NativeErrorCode == ErrorCancelled)
                            throw new InvalidOperationException("已取消 Windows 管理员授权。");
                        throw;
                    }
                }
            }
            if (error == 0) return;
            if (error == ErrorCancelled) throw new InvalidOperationException("已取消 Windows 管理员操作。");
            if (error == DadDisabled) throw new InvalidOperationException("所选网卡的 IPv4 地址冲突检测已关闭，无法安全配置。");
            if (error == NotConnected) throw new InvalidOperationException("所选实体有线网卡已断开，请重新接线后再试。");
            if (error == ErrorAlreadyExists || error == AddressConflict)
                throw new InvalidOperationException("维护地址 " + MaintenanceNetwork.TemporaryAddress + " 已被占用。");
            throw new Win32Exception(error);
        }

        internal static int RunElevatedCommand(string[] args)
        {
            Guid adapter;
            uint marker;
            int callerPid;
            long callerStart;
            if (args.Length != 6 || (args[1] != "add" && args[1] != "remove") ||
                !Guid.TryParseExact(args[2], "N", out adapter) ||
                !UInt32.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out marker) ||
                marker == 0 || marker > 0x1000000 ||
                !Int32.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out callerPid) ||
                !Int64.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out callerStart))
                return 87;
            try
            {
                return ChangeWithGate(args[1] == "add", adapter, marker, delegate
                {
                    try
                    {
                        using (Process caller = Process.GetProcessById(callerPid))
                            return !caller.HasExited && caller.StartTime.ToUniversalTime().Ticks == callerStart;
                    }
                    catch (ArgumentException) { return false; }
                    catch (InvalidOperationException) { return false; }
                });
            }
            catch (Win32Exception ex) { return ex.NativeErrorCode; }
        }

        private static Mutex EnterNativeGate(Guid adapter)
        {
            Mutex gate = new Mutex(false, @"Local\SeccPackager-NativeMaintenance-" + adapter.ToString("N"));
            try { gate.WaitOne(); }
            catch (AbandonedMutexException) { }
            catch { gate.Dispose(); throw; }
            return gate;
        }

        private static int ChangeWithGate(bool add, Guid adapter, uint marker, Func<bool> callerAlive)
        {
            using (Mutex gate = EnterNativeGate(adapter))
            {
                try
                {
                    if (callerAlive != null && !callerAlive()) return ErrorCancelled;
                    return ChangeLocalAddress(add, adapter, marker);
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        private static int ChangeLocalAddress(bool add, Guid adapter, uint marker)
        {
            InterfaceRow selected;
            if (!TryConnectedEthernet(adapter, out selected)) return NotConnected;
            UnicastRow row;
            MaintenanceAddressState state = ReadAddress(selected.Luid, marker, out row);
            if (!add)
            {
                if (state == MaintenanceAddressState.Absent || state == MaintenanceAddressState.OtherOwner) return 0;
                int error = DeleteUnicastIpAddressEntry(ref row);
                return error == ErrorNotFound ? 0 : error;
            }

            if (state != MaintenanceAddressState.Absent || new WindowsMaintenanceNetwork().AddressInUseElsewhere(adapter))
                return AddressConflict;
            IpInterfaceRow ipInterface = new IpInterfaceRow { Family = AfInet, Luid = selected.Luid };
            int status = GetIpInterfaceEntry(ref ipInterface);
            if (status != 0) return status;
            if (ipInterface.DadTransmits == 0) return DadDisabled;

            row = AddressRow(selected.Luid, MaintenanceNetwork.TemporaryAddress);
            row.PrefixOrigin = (int)PrefixOrigin.Manual;
            row.SuffixOrigin = (int)SuffixOrigin.Manual;
            row.PrefixLength = MaintenanceNetwork.PrefixLength;
            row.SkipAsSource = 1;
            row.DadState = DuplicateAddressDetectionState.Tentative;
            row.PreferredLifetime = PreferredLifetime;
            row.ValidLifetime = PreferredLifetime + marker;
            return CreateUnicastIpAddressEntry(ref row);
        }
    }
}
