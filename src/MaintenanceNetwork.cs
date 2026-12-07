using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace SeccFirmwarePackager
{
    internal sealed class MaintenanceAdapter
    {
        public readonly Guid Id;
        public readonly string Name;

        public MaintenanceAdapter(Guid id, string name)
        {
            Id = id;
            Name = name;
        }

        public override string ToString() { return Name; }
    }

    internal sealed class Ipv4Configuration
    {
        public bool Dhcp;
        public string[] StaticAddresses;
        public string[] Gateways;
        public IPAddress[] Sources;
    }

    internal enum MaintenanceAddressState { Absent, OtherOwner, Tentative, Duplicate, Preferred, Unavailable }

    internal interface IMaintenanceNetworkSystem
    {
        IList<MaintenanceAdapter> ConnectedAdapters();
        Ipv4Configuration ReadConfiguration(Guid adapter);
        MaintenanceAddressState ReadMaintenanceAddress(Guid adapter, uint marker);
        bool AddressInUseElsewhere(Guid adapter);
        void AddAddress(Guid adapter, uint marker);
        void RemoveAddress(Guid adapter, uint marker);
        bool Probe(Guid adapter, IPAddress source);
        IAsyncResult BeginConnect(Socket socket, Guid adapter, IPAddress source, IPEndPoint device);
    }

    internal sealed class MaintenanceConnection
    {
        internal readonly Guid Adapter;
        internal readonly Func<Socket, IPEndPoint, IAsyncResult> BeginConnect;

        internal MaintenanceConnection(Guid adapter, Func<Socket, IPEndPoint, IAsyncResult> beginConnect)
        {
            Adapter = adapter;
            BeginConnect = beginConnect;
        }
    }

    internal sealed class MaintenanceNetwork
    {
        internal static readonly IPAddress DeviceAddress = IPAddress.Parse("192.168.198.50");
        internal const int DevicePort = 8090;
        internal static readonly IPAddress TemporaryAddress = IPAddress.Parse("192.168.198.51");
        internal const byte PrefixLength = 24;

        private readonly IMaintenanceNetworkSystem system;
        private readonly string directory;

        private sealed class Snapshot
        {
            public uint Marker;
            public Ipv4Configuration Original;
        }

        internal MaintenanceNetwork(IMaintenanceNetworkSystem system, string directory)
        {
            this.system = system;
            this.directory = directory;
        }

        internal static MaintenanceNetwork CreateDefault()
        {
            return new MaintenanceNetwork(new WindowsMaintenanceNetwork(),
                Path.Combine(AppearanceSettings.DirectoryPath(), "maintenance-ip"));
        }

        internal bool HasSnapshots
        {
            get
            {
                try { return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.ipv4").Any(); }
                catch (IOException) { return true; }
                catch (UnauthorizedAccessException) { return true; }
            }
        }

        internal IList<MaintenanceAdapter> Candidates(bool restore)
        {
            return system.ConnectedAdapters().Where(adapter => !restore || File.Exists(PathFor(adapter.Id))).ToList();
        }

        internal MaintenanceConnection Configure(MaintenanceAdapter adapter, Action<string> report, out string message)
        {
            using (Mutex gate = LockAdapter(adapter.Id))
            {
                try
                {
                    Guid id = adapter.Id;
                    string endpoint = DeviceAddress + ":" + DevicePort;
                    Ipv4Configuration configuration = system.ReadConfiguration(id);
                    foreach (IPAddress source in configuration.Sources)
                    {
                        report("正在探测设备端口 " + endpoint + "，源 IPv4 " + source + "。");
                        if (!system.Probe(id, source)) continue;
                        message = "沿用现有地址 " + source + "，已连通 " + endpoint + "。";
                        return Connection(id, source);
                    }

                    string temporary = TemporaryAddress + "/" + PrefixLength;
                    report("正在检查临时地址 " + temporary + " 是否占用。");
                    Snapshot snapshot = ReadSnapshot(id);
                    MaintenanceAddressState state = system.ReadMaintenanceAddress(id, snapshot == null ? 0 : snapshot.Marker);
                    if (state == MaintenanceAddressState.OtherOwner || system.AddressInUseElsewhere(id))
                        throw new InvalidOperationException("维护地址 " + TemporaryAddress + " 已被占用。");

                    if (snapshot == null) snapshot = SaveSnapshot(id, configuration);
                    if (state == MaintenanceAddressState.Absent)
                    {
                        report("正在设置临时地址 " + temporary + "。");
                        system.AddAddress(id, snapshot.Marker);
                    }

                    report("正在检查临时地址 " + temporary + " 是否冲突。");
                    DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                    do
                    {
                        state = system.ReadMaintenanceAddress(id, snapshot.Marker);
                        if (state != MaintenanceAddressState.Tentative) break;
                        Thread.Sleep(250);
                    }
                    while (DateTime.UtcNow < deadline);

                    if (state == MaintenanceAddressState.Duplicate || state == MaintenanceAddressState.OtherOwner)
                        throw new InvalidOperationException("维护地址 " + TemporaryAddress + " 冲突，可一键还原。");
                    if (state != MaintenanceAddressState.Preferred)
                        throw new InvalidOperationException("维护地址未通过 Windows 地址冲突检测，可一键还原。");
                    report("维护地址 " + temporary + " 已可用，正在探测设备端口 " + endpoint + "。");
                    if (!system.Probe(id, TemporaryAddress))
                        throw new InvalidOperationException("维护地址 " + temporary + " 已就绪，无法连接 " +
                            endpoint + "。可一键还原。");

                    message = "维护地址 " + temporary + " 已连通 " + endpoint + "。";
                    return Connection(id, TemporaryAddress);
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        private MaintenanceConnection Connection(Guid id, IPAddress source)
        {
            return new MaintenanceConnection(id, (socket, device) => system.BeginConnect(socket, id, source, device));
        }

        internal string Restore(MaintenanceAdapter adapter, Action<string> report)
        {
            using (Mutex gate = LockAdapter(adapter.Id))
            {
                try
                {
                    Snapshot snapshot = ReadSnapshot(adapter.Id);
                    if (snapshot == null) throw new InvalidOperationException("所选网卡无可还原的原配置。");
                    report("正在移除临时地址 " + TemporaryAddress + "。");
                    system.RemoveAddress(adapter.Id, snapshot.Marker);
                    MaintenanceAddressState state = system.ReadMaintenanceAddress(adapter.Id, snapshot.Marker);
                    string removal = "临时地址 " + TemporaryAddress;
                    bool toolAddressRemains = state != MaintenanceAddressState.Absent && state != MaintenanceAddressState.OtherOwner;
                    if (state == MaintenanceAddressState.Absent) removal += " 已清除";
                    else if (state == MaintenanceAddressState.OtherOwner) removal += " 由其他配置使用，已保留";
                    else removal += " 仍存在";

                    report(removal + "。正在核对原网卡配置。");
                    Ipv4Configuration actual;
                    try { actual = system.ReadConfiguration(adapter.Id); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException(removal + "。无法核对原网卡配置：" +
                            ex.Message + "，保留还原记录。", ex);
                    }
                    Ipv4Configuration original = snapshot.Original;
                    List<string> differences = new List<string>();
                    if (actual.Dhcp != original.Dhcp) differences.Add("DHCP 状态");
                    if (!new HashSet<string>(original.StaticAddresses).SetEquals(actual.StaticAddresses))
                        differences.Add("静态 IPv4 地址");
                    if (!original.Dhcp && !new HashSet<string>(original.Gateways).SetEquals(actual.Gateways))
                        differences.Add("IPv4 网关");
                    if (differences.Count != 0)
                        throw new InvalidOperationException(removal + "。网卡配置与原配置有差异（" +
                            String.Join("、", differences) + "），保留还原记录。");
                    if (toolAddressRemains)
                        throw new InvalidOperationException(removal + "，保留还原记录。");

                    File.Delete(PathFor(adapter.Id));
                    return removal + (original.Dhcp ? "。原 DHCP 配置核对通过。" : "。原静态 IPv4 配置核对通过。");
                }
                finally { gate.ReleaseMutex(); }
            }
        }

        internal static Mutex LockAdapter(Guid id)
        {
            Mutex gate = new Mutex(false, @"Local\SeccPackager-Maintenance-" + id.ToString("N"));
            try
            {
                try { if (gate.WaitOne(0)) return gate; }
                catch (AbandonedMutexException) { return gate; }
                throw new InvalidOperationException("所选网卡正在由另一个工具窗口处理。");
            }
            catch { gate.Dispose(); throw; }
        }

        private string PathFor(Guid id) { return Path.Combine(directory, id.ToString("N") + ".ipv4"); }

        private Snapshot SaveSnapshot(Guid id, Ipv4Configuration original)
        {
            uint marker = (BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) & 0xffffff) + 1;
            Directory.CreateDirectory(directory);
            string temporary = PathFor(id) + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                using (StreamWriter writer = new StreamWriter(stream))
                {
                    writer.WriteLine("SECC-MAINTENANCE-IP-1");
                    writer.WriteLine(id.ToString("N"));
                    writer.WriteLine(marker.ToString(CultureInfo.InvariantCulture));
                    writer.WriteLine(original.Dhcp ? "DHCP" : "Static");
                    writer.WriteLine(String.Join(",", original.StaticAddresses));
                    writer.WriteLine(String.Join(",", original.Gateways));
                    writer.Flush();
                    stream.Flush(true);
                }
                File.Move(temporary, PathFor(id));
            }
            finally { File.Delete(temporary); }
            return new Snapshot { Marker = marker, Original = original };
        }

        private Snapshot ReadSnapshot(Guid id)
        {
            string[] lines;
            try { lines = File.ReadAllLines(PathFor(id)); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }

            uint marker;
            if (lines.Length != 6 || lines[0] != "SECC-MAINTENANCE-IP-1" || lines[1] != id.ToString("N") ||
                !UInt32.TryParse(lines[2], NumberStyles.None, CultureInfo.InvariantCulture, out marker) ||
                marker == 0 || marker > 0x1000000 || (lines[3] != "DHCP" && lines[3] != "Static"))
                throw new InvalidDataException("原网卡配置记录无法读取，已保留该记录。");

            return new Snapshot
            {
                Marker = marker,
                Original = new Ipv4Configuration
                {
                    Dhcp = lines[3] == "DHCP",
                    StaticAddresses = lines[4].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                    Gateways = lines[5].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                }
            };
        }
    }
}
