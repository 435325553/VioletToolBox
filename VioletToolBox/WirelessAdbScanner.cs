using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SmartTool
{
    /// <summary>
    /// 局域网无线 ADB 自动探测与连接。
    /// 探测范围：5555（标准无线调试 / 已 tcpip 设备）+ 常见模拟器 adb 端口；
    /// 本机 127.0.0.1 走完整的模拟器端口表（夜神、逍遥、雷电、MuMu、BlueStacks、AVD 多开等）。
    /// 由 Window1（紫罗兰工具箱-无线调试）调用。
    /// </summary>
    internal static class WirelessAdbScanner
    {
        /// <summary>
        /// 需要探测的 adb 端口。5555 是标准无线调试端口，其余为模拟器 / 多开实例的常用 adb 端口：
        /// 5554-5559 AVD 与雷电多开、7555-7556 MuMu 12、21503/21513/21523 逍遥模拟器多开、
        /// 62001/62025/62026/62027 夜神与多开、5565 BlueStacks 部分版本。
        /// </summary>
        public static readonly int[] ProbePorts =
        {
            5555,
            5554, 5556, 5557, 5559,
            7555, 7556,
            21503, 21513, 21523,
            62001, 62025, 62026, 62027,
            5565
        };

        private const int LanProbeTimeoutMs = 400;
        private const int LocalProbeTimeoutMs = 250;
        private const int MaxConcurrency = 512;
        private const int MaxHostsPerSubnet = 1024;

        /// <summary>启动前先跑一次设备列表，保证 adb server 在线。</summary>
        public static Task EnsureAdbServerAsync()
        {
            return RunAdbAsync("start-server", 20000);
        }

        /// <summary>扫描本机与局域网内的无线 ADB 端点（只做 TCP 探测，不连接）。</summary>
        public static async Task<List<WirelessAdbEndpoint>> ScanAsync(
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            var found = new List<WirelessAdbEndpoint>();
            var foundLock = new object();
            var subnets = GetLocalSubnets();

            // 探测任务清单：先本机模拟器端口，再局域网各主机
            var probeTargets = new List<(string Host, int Port, bool IsLocalEmulator)>();
            foreach (var port in ProbePorts)
            {
                probeTargets.Add(("127.0.0.1", port, true));
            }

            var lanHosts = new List<(string Host, bool IsSelf)>();
            foreach (var subnet in subnets)
            {
                progress?.Report($"扫描网段 {subnet.Display}（{subnet.InterfaceName}）");
                foreach (var host in subnet.EnumerateHosts())
                {
                    lanHosts.Add((host, host == subnet.LocalAddress));
                }
            }

            foreach (var host in lanHosts)
            {
                foreach (var port in ProbePorts)
                {
                    probeTargets.Add((host.Host, port, false));
                }
            }

            int total = probeTargets.Count;
            int done = 0;
            using var gate = new SemaphoreSlim(MaxConcurrency);
            var tasks = new List<Task>(total);

            foreach (var target in probeTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);

                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        int timeout = target.IsLocalEmulator ? LocalProbeTimeoutMs : LanProbeTimeoutMs;
                        if (await IsPortOpenAsync(target.Host, target.Port, timeout, cancellationToken).ConfigureAwait(false))
                        {
                            lock (foundLock)
                            {
                                if (!found.Any(e => e.Endpoint == $"{target.Host}:{target.Port}"))
                                {
                                    found.Add(new WirelessAdbEndpoint
                                    {
                                        Host = target.Host,
                                        Port = target.Port,
                                        IsLocalEmulator = target.IsLocalEmulator,
                                        State = "待连接"
                                    });
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch
                    {
                    }
                    finally
                    {
                        gate.Release();
                        int current = Interlocked.Increment(ref done);
                        if (current % 32 == 0 || current == total)
                        {
                            progress?.Report($"正在探测 {current}/{total} 个端口…");
                        }
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // 本机 IP 与本机模拟器是同一台设备，按端口去重，避免重复 connect 同一实例
            var localPorts = new HashSet<int>(found.Where(e => e.IsLocalEmulator).Select(e => e.Port));
            var selfAddresses = new HashSet<string>(lanHosts.Where(h => h.IsSelf).Select(h => h.Host));
            found.RemoveAll(e => !e.IsLocalEmulator && selfAddresses.Contains(e.Host) && localPorts.Contains(e.Port));

            return found
                .OrderBy(e => e.IsLocalEmulator ? 0 : 1)
                .ThenBy(e => e.Port)
                .ToList();
        }

        /// <summary>
        /// 对扫描到的端点执行 adb connect，并用 adb devices -l 回读真实状态。
        /// 返回的列表已填好 State（已连接 / 未授权 / 离线 / 连接失败）。
        /// </summary>
        public static async Task ConnectAsync(
            IReadOnlyList<WirelessAdbEndpoint> endpoints,
            IProgress<string>? progress,
            CancellationToken cancellationToken)
        {
            if (endpoints.Count == 0)
            {
                return;
            }

            await EnsureAdbServerAsync().ConfigureAwait(false);

            foreach (var endpoint in endpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"正在连接 {endpoint.Endpoint}（{endpoint.Source}）…");

                var output = await RunAdbCaptureAsync($"connect {endpoint.Endpoint}", 15000).ConfigureAwait(false);
                if (LooksLikeConnectFailure(output))
                {
                    endpoint.State = "连接失败";
                }
                else
                {
                    endpoint.State = "已连接";
                }
            }

            // 用设备列表核对真实状态，防止 adb 报成功但其实 offline / unauthorized
            var states = await ReadDeviceStatesAsync().ConfigureAwait(false);
            foreach (var endpoint in endpoints)
            {
                if (states.TryGetValue(endpoint.Endpoint, out var info))
                {
                    endpoint.State = info.State;
                    endpoint.Model = info.Model;
                }
                else if (endpoint.State == "已连接")
                {
                    endpoint.State = "离线";
                }
            }
        }

        /// <summary>断开某个端点（列表里右键/按钮用）。</summary>
        public static async Task DisconnectAsync(WirelessAdbEndpoint endpoint)
        {
            await RunAdbCaptureAsync($"disconnect {endpoint.Endpoint}", 10000).ConfigureAwait(false);
            endpoint.State = "已断开";
        }

        /// <summary>
        /// 安卓 11+ 配对码配对：adb pair host:pairPort code。
        /// 配对成功后 adb 会记住这台机器，后续 connect 不再需要配对码。
        /// </summary>
        public static async Task<(bool Success, string Output)> PairAsync(string host, int pairPort, string code)
        {
            await EnsureAdbServerAsync().ConfigureAwait(false);
            var output = await RunAdbCaptureAsync($"pair {host}:{pairPort} {code}", 30000).ConfigureAwait(false);
            bool ok = output.IndexOf("Successfully paired", StringComparison.OrdinalIgnoreCase) >= 0;
            return (ok, output.Trim());
        }

        /// <summary>
        /// 用 mDNS 找安卓 11+ 无线调试的真实连接端口（_adb-tls-connect._tcp）。
        /// 配对后连接端口是随机的，不在 ProbePorts 里，这一步就是补这个缺口。
        /// </summary>
        public static async Task<List<WirelessAdbEndpoint>> DiscoverMdnsEndpointsAsync()
        {
            var list = new List<WirelessAdbEndpoint>();

            string output;
            try
            {
                output = await RunAdbCaptureAsync("mdns services", 15000).ConfigureAwait(false);
            }
            catch
            {
                return list;
            }

            foreach (var rawLine in output.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || !line.Contains("_adb-tls-connect", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // 形如：adb-XXXX\t_adb-tls-connect._tcp\t192.168.2.191:37543（个别版本用空格分隔）
                var parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                }

                var address = parts.Length > 0 ? parts[parts.Length - 1].Trim() : "";
                int colon = address.LastIndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string host = address.Substring(0, colon);
                if (!int.TryParse(address.Substring(colon + 1), out int port))
                {
                    continue;
                }

                if (!list.Any(x => x.Host == host && x.Port == port))
                {
                    list.Add(new WirelessAdbEndpoint { Host = host, Port = port, State = "待连接" });
                }
            }

            return list;
        }

        /// <summary>连接单个 host:port，并回读真实状态。</summary>
        public static async Task<WirelessAdbEndpoint> ConnectSingleAsync(string host, int port, IProgress<string>? progress = null)
        {
            var endpoint = new WirelessAdbEndpoint { Host = host, Port = port, State = "待连接" };
            await ConnectAsync(new[] { endpoint }, progress, CancellationToken.None).ConfigureAwait(false);
            return endpoint;
        }

        public static string BuildConnectSummary(IReadOnlyList<WirelessAdbEndpoint> endpoints)
        {
            int connected = endpoints.Count(e => e.State == "已连接" || e.State == "device");
            int unauthorized = endpoints.Count(e => e.State.Contains("未授权") || e.State.Contains("unauthorized"));
            int failed = endpoints.Count - connected - unauthorized;

            var sb = new StringBuilder();
            sb.Append($"扫描到 {endpoints.Count} 个端点：已连接 {connected} 个");
            if (unauthorized > 0)
            {
                sb.Append($"，未授权 {unauthorized} 个（请在手机上点“允许调试”，或安卓 11+ 先在“无线调试-使用配对码配对”里配对）");
            }
            if (failed > 0)
            {
                sb.Append($"，未连接 {failed} 个");
            }
            return sb.ToString();
        }

        private static bool LooksLikeConnectFailure(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return false;
            }

            var text = output.ToLowerInvariant();
            if (text.Contains("cannot connect") || text.Contains("failed to connect") || text.Contains("unable to connect"))
            {
                return true;
            }
            if (text.Contains("connection refused") || text.Contains("actively refused"))
            {
                return true;
            }
            return false;
        }

        private static async Task<Dictionary<string, (string State, string Model)>> ReadDeviceStatesAsync()
        {
            var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                var output = await RunAdbCaptureAsync("devices -l", 15000).ConfigureAwait(false);
                map.Clear();

                foreach (var rawLine in output.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var parts = Regex.Split(line, @"\s+");
                    if (parts.Length < 2)
                    {
                        continue;
                    }

                    // 只收集网络端点（ip:port），USB 设备不在本功能范围内
                    if (!Regex.IsMatch(parts[0], @"^[0-9a-zA-Z\.\-]+:\d+$"))
                    {
                        continue;
                    }

                    string state = parts[1];
                    var modelMatch = Regex.Match(line, @"model:(\S+)");

                    string normalized;
                    if (state == "device")
                    {
                        normalized = "已连接";
                    }
                    else if (state == "unauthorized")
                    {
                        normalized = "未授权";
                    }
                    else if (state == "offline")
                    {
                        normalized = "离线";
                    }
                    else
                    {
                        normalized = state;
                    }

                    map[parts[0]] = (normalized, modelMatch.Success ? modelMatch.Groups[1].Value.Replace('_', ' ') : "");
                }

                if (map.Count > 0 || attempt == 2)
                {
                    break;
                }

                await Task.Delay(300).ConfigureAwait(false);
            }

            return map;
        }

        private static async Task<bool> IsPortOpenAsync(string host, int port, int timeoutMs, CancellationToken cancellationToken)
        {
            using var client = new TcpClient();
            try
            {
                Task connectTask = client.ConnectAsync(host, port);
                var completed = await Task.WhenAny(connectTask, Task.Delay(timeoutMs, cancellationToken)).ConfigureAwait(false);
                if (completed != connectTask)
                {
                    return false;
                }

                await connectTask.ConfigureAwait(false);
                return client.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static List<LocalSubnet> GetLocalSubnets()
        {
            var result = new List<LocalSubnet>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                {
                    continue;
                }
                if (IsVirtualAdapter(nic))
                {
                    continue;
                }

                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }
                    if (IPAddress.IsLoopback(unicast.Address))
                    {
                        continue;
                    }

                    var subnet = LocalSubnet.TryCreate(nic.Name, unicast.Address, unicast.IPv4Mask);
                    if (subnet == null)
                    {
                        continue;
                    }
                    if (seen.Add(subnet.Display + "|" + subnet.LocalAddress))
                    {
                        result.Add(subnet);
                    }
                }
            }

            return result;
        }

        private static bool IsVirtualAdapter(NetworkInterface nic)
        {
            string text = (nic.Name + " " + nic.Description).ToLowerInvariant();
            string[] keywords =
            {
                "vmware", "virtualbox", "hyper-v", "vethernet", "tap-", "tap adapter", "wsl",
                "docker", "tailscale", "zerotier", "clash", "vpn", "radmin", "hamachi",
                "loopback", "npcap", "virtual", "虚拟", "vmnet", "tunnel"
            };

            return keywords.Any(text.Contains);
        }

        /// <summary>adb 路径解析，和主窗口 GetToolPath 保持一致的优先级。</summary>
        public static string ResolveAdbPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new List<string>
            {
                Path.Combine(Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? "", "platform-tools", "adb.exe"),
                Path.Combine(baseDir, "platform-tools", "adb.exe"),
                Path.Combine(Directory.GetParent(baseDir)?.FullName ?? "", "platform-tools", "adb.exe"),
                "adb.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local", "Android", "Sdk", "platform-tools", "adb.exe")
            };

            foreach (var path in candidates)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    return path;
                }
            }

            return "adb.exe";
        }

        private static Task RunAdbAsync(string arguments, int timeoutMs)
        {
            return RunAdbCaptureAsync(arguments, timeoutMs);
        }

        private static Task<string> RunAdbCaptureAsync(string arguments, int timeoutMs)
        {
            return Task.Run(() =>
            {
                string adbPath = ResolveAdbPath();
                string workingDir = Path.GetDirectoryName(adbPath) ?? AppDomain.CurrentDomain.BaseDirectory;

                var psi = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    StandardErrorEncoding = new UTF8Encoding(false),
                    WorkingDirectory = workingDir
                };

                try
                {
                    using var process = new Process { StartInfo = psi };
                    if (!process.Start())
                    {
                        return string.Empty;
                    }

                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var stderrTask = process.StandardError.ReadToEndAsync();

                    if (!process.WaitForExit(timeoutMs))
                    {
                        try
                        {
                            process.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                        }
                        return string.Empty;
                    }

                    string stdout = stdoutTask.GetAwaiter().GetResult();
                    string stderr = stderrTask.GetAwaiter().GetResult();
                    return stdout + (string.IsNullOrEmpty(stderr) ? "" : Environment.NewLine + stderr);
                }
                catch
                {
                    return string.Empty;
                }
            });
        }

        /// <summary>本机某个网卡的可用地址段。</summary>
        private sealed class LocalSubnet
        {
            public string InterfaceName { get; private init; } = "";
            public string LocalAddress { get; private init; } = "";
            public uint Network { get; private init; }
            public uint Mask { get; private init; }
            public int PrefixLength { get; private init; }

            public string Display => $"{ToAddress(Network)}/{PrefixLength}";

            public static LocalSubnet? TryCreate(string interfaceName, IPAddress address, IPAddress? mask)
            {
                if (mask == null)
                {
                    return null;
                }

                uint ip = ToUInt32(address);
                uint m = ToUInt32(mask);
                int prefix = 0;
                for (uint bit = 0x80000000; bit != 0; bit >>= 1)
                {
                    if ((m & bit) == 0)
                    {
                        break;
                    }
                    prefix++;
                }

                if (prefix < 8)
                {
                    return null;
                }

                // 169.254.x.x 是没拿到 DHCP 的自动私有地址，连不通任何设备
                if ((ip & 0xFFFF0000) == 0xA9FE0000)
                {
                    return null;
                }

                // /31、/32 是点对点或单机地址，扫了也没意义
                if (prefix >= 31)
                {
                    return null;
                }

                // 大网段（如 /16）只扫本机所在的 /24，避免一次扫出几万个地址
                if (prefix < 24)
                {
                    m = 0xFFFFFF00;
                    prefix = 24;
                }

                return new LocalSubnet
                {
                    InterfaceName = interfaceName,
                    LocalAddress = address.ToString(),
                    Mask = m,
                    Network = ip & m,
                    PrefixLength = prefix
                };
            }

            public IEnumerable<string> EnumerateHosts()
            {
                int hostBits = 32 - PrefixLength;
                long count = 1L << hostBits;
                uint self = ToUInt32(IPAddress.Parse(LocalAddress));

                long emitted = 0;
                for (long offset = 1; offset < count - 1; offset++)
                {
                    uint candidate = Network + (uint)offset;
                    if (candidate == self)
                    {
                        continue;
                    }

                    string address = ToAddress(candidate).ToString();
                    yield return address;

                    emitted++;
                    if (emitted >= MaxHostsPerSubnet)
                    {
                        yield break;
                    }
                }
            }

            private static uint ToUInt32(IPAddress address)
            {
                var bytes = address.GetAddressBytes();
                return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
            }

            /// <summary>uint 转 IPv4，必须按大端顺序取字节，不能用 BitConverter（小端会得到反向地址）。</summary>
            private static IPAddress ToAddress(uint value)
            {
                return new IPAddress(new[]
                {
                    (byte)((value >> 24) & 0xFF),
                    (byte)((value >> 16) & 0xFF),
                    (byte)((value >> 8) & 0xFF),
                    (byte)(value & 0xFF)
                });
            }
        }
    }

    /// <summary>单个无线 ADB 探测结果（XAML 绑定用，属性必须为 public）。</summary>
    public sealed class WirelessAdbEndpoint
    {
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public bool IsLocalEmulator { get; set; }
        public string State { get; set; } = "待连接";
        public string Model { get; set; } = "";

        public string Endpoint => $"{Host}:{Port}";

        public string Source => IsLocalEmulator ? "本机模拟器" : "局域网";

        public string DisplayText
        {
            get
            {
                string text = $"{Endpoint}  [{Source}]  {State}";
                if (!string.IsNullOrEmpty(Model))
                {
                    text += $"  {Model}";
                }
                return text;
            }
        }
    }
}
