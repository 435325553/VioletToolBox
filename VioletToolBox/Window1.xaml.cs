using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using MessageBox = System.Windows.MessageBox;

namespace SmartTool
{
    /// <summary>
    /// Window1.xaml 的交互逻辑
    /// </summary>
    public partial class Window1 : Window
    {
        private readonly ObservableCollection<WirelessAdbEndpoint> _scanResults = new ObservableCollection<WirelessAdbEndpoint>();
        private CancellationTokenSource? _scanCts;
        private bool _scanRunning;

        public Window1()
        {
            InitializeComponent();

            ScanResultListBox.ItemsSource = _scanResults;
            Loaded += Window1_Loaded;
            Closing += Window1_Closing;
        }

        private async void Window1_Loaded(object sender, RoutedEventArgs e)
        {
            if (AutoScanOnOpenCheckBox.IsChecked == true)
            {
                await StartScanAsync(AutoConnectAfterScanCheckBox.IsChecked == true);
            }
        }

        private void Window1_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            try
            {
                _scanCts?.Cancel();
            }
            catch
            {
            }
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                this.DragMove();
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            // 关闭当前窗口，不影响主窗口
            this.Close();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            this.WindowState = WindowState.Minimized;
        }

        /// <summary>Esc 直接关窗口，避免无边框窗口关不掉。</summary>
        private void Window1_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void TextBox_TextChanged(object sender, TextChangedEventArgs e)
        {

        }

        private async void WiredToWirelessButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string port = (PortTextBox.Text ?? "").Trim();
                string ip = (IpTextBox.Text ?? "").Trim();

                if (string.IsNullOrWhiteSpace(port) || !int.TryParse(port, out _))
                {
                    MessageBox.Show("请输入有效的端口号，例如 5555。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (string.IsNullOrWhiteSpace(ip))
                {
                    MessageBox.Show("请输入有效的 IPv4 地址。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                int codeTcpip = await RunAdbAsync($"tcpip {port}");
                if (codeTcpip != 0)
                {
                    MessageBox.Show("请确保工具已连接正确设备", "失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                int codeConnect = await RunAdbAsync($"connect {ip}:{port}");
                if (codeConnect == 0)
                {
                    MessageBox.Show($"已连接到 {ip}:{port}", "连接成功", MessageBoxButton.OK, MessageBoxImage.Information);
                    NotifyOwnerRefreshDeviceList();
                }
                else
                {
                    MessageBox.Show("执行 adb connect 失败，请确认IP地址与端口可达。", "执行失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"执行无线连接过程时发生错误：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private Task<int> RunAdbAsync(string args)
        {
            return Task.Run(() =>
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string platformTools = System.IO.Path.Combine(baseDir, "platform-tools");
                string adbPath = System.IO.Path.Combine(platformTools, "adb.exe");

                var psi = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = platformTools
                };

                using (var p = new Process { StartInfo = psi })
                {
                    if (!System.IO.File.Exists(adbPath))
                    {
                        throw new System.IO.FileNotFoundException("未找到 adb.exe，请将 platform-tools 放在程序同目录。", adbPath);
                    }
                    p.Start();
                    string output = p.StandardOutput.ReadToEnd();
                    string error = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    return p.ExitCode;
                }
            });
        }

        // ================= 局域网无线 ADB 自动探测 / 自动连接 =================

        private async void ScanLanButton_Click(object sender, RoutedEventArgs e)
        {
            await StartScanAsync(false);
        }

        private async void ScanAndConnectButton_Click(object sender, RoutedEventArgs e)
        {
            await StartScanAsync(true);
        }

        private async void ConnectSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            if (ScanResultListBox.SelectedItem is not WirelessAdbEndpoint selected)
            {
                return;
            }

            await ConnectEndpointsAsync(new List<WirelessAdbEndpoint> { selected });
        }

        private async void DisconnectSelectedButton_Click(object sender, RoutedEventArgs e)
        {
            if (ScanResultListBox.SelectedItem is not WirelessAdbEndpoint selected)
            {
                return;
            }

            try
            {
                await WirelessAdbScanner.DisconnectAsync(selected);
                ScanResultListBox.Items.Refresh();
                ScanProgressTextBlock.Text = $"已断开 {selected.Endpoint}";
            }
            catch (Exception ex)
            {
                ScanProgressTextBlock.Text = $"断开失败：{ex.Message}";
            }
        }

        private void CancelScanButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _scanCts?.Cancel();
                ScanProgressTextBlock.Text = "正在停止…";
            }
            catch
            {
            }
        }

        private void ScanResultListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            bool hasSelection = ScanResultListBox.SelectedItem is WirelessAdbEndpoint;
            ConnectSelectedButton.IsEnabled = hasSelection && !_scanRunning;
            DisconnectSelectedButton.IsEnabled = hasSelection && !_scanRunning;

            // 选中即回填 IP / 端口，方便接着用上面的“有线转无线连接”
            if (ScanResultListBox.SelectedItem is WirelessAdbEndpoint endpoint)
            {
                IpTextBox.Text = endpoint.Host;
                PortTextBox.Text = endpoint.Port.ToString();
            }
        }

        private async Task StartScanAsync(bool autoConnect)
        {
            if (_scanRunning)
            {
                return;
            }

            _scanRunning = true;
            _scanCts = new CancellationTokenSource();
            var token = _scanCts.Token;
            SetScanningUi(true);

            var progress = new Progress<string>(SetStatus);

            try
            {
                Ui(() => _scanResults.Clear());
                SetStatus("正在收集本机网段…");

                await WirelessAdbScanner.EnsureAdbServerAsync();

                var found = await WirelessAdbScanner.ScanAsync(progress, token);
                token.ThrowIfCancellationRequested();

                Ui(() =>
                {
                    foreach (var endpoint in found)
                    {
                        _scanResults.Add(endpoint);
                    }
                });

                if (found.Count == 0)
                {
                    SetStatus("未发现无线 ADB 端点：请确认手机已开启无线调试（或已 adb tcpip 5555），模拟器已启动，且设备与电脑在同一局域网。");
                    return;
                }

                SetStatus($"发现 {found.Count} 个端点" + (autoConnect ? "，开始自动连接…" : "，点“连接选中”手动连接。"));

                if (autoConnect)
                {
                    await ConnectEndpointsAsync(found);
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("已停止扫描");
            }
            catch (Exception ex)
            {
                SetStatus($"扫描失败：{ex.Message}");
            }
            finally
            {
                _scanRunning = false;
                _scanCts?.Dispose();
                _scanCts = null;
                Ui(() =>
                {
                    SetScanningUi(false);
                    ScanResultListBox_SelectionChanged(ScanResultListBox, null!);
                });
            }
        }

        private async Task ConnectEndpointsAsync(List<WirelessAdbEndpoint> endpoints)
        {
            if (endpoints.Count == 0)
            {
                return;
            }

            var token = _scanCts?.Token ?? CancellationToken.None;
            var progress = new Progress<string>(SetStatus);

            try
            {
                await WirelessAdbScanner.ConnectAsync(endpoints, progress, token);

                var connected = endpoints.FirstOrDefault(x => x.State == "已连接");

                Ui(() =>
                {
                    ScanResultListBox.Items.Refresh();
                    ScanProgressTextBlock.Text = WirelessAdbScanner.BuildConnectSummary(endpoints);

                    if (connected != null)
                    {
                        ScanResultListBox.SelectedItem = connected;
                        IpTextBox.Text = connected.Host;
                        PortTextBox.Text = connected.Port.ToString();
                    }
                });

                if (connected != null)
                {
                    NotifyOwnerRefreshDeviceList();
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("已停止连接");
            }
            catch (Exception ex)
            {
                SetStatus($"连接失败：{ex.Message}");
            }
        }

        // ================= 安卓 11+ 配对码配对（adb pair） =================

        private async void PairConnectButton_Click(object sender, RoutedEventArgs e)
        {
            string address = (PairAddressTextBox.Text ?? "").Trim();
            string code = (PairCodeTextBox.Text ?? "").Trim();

            if (!TryParseHostPort(address, out string host, out int pairPort))
            {
                MessageBox.Show("配对地址要写成 IP:端口，例如 192.168.2.191:41234。\n这个地址在手机「无线调试 - 使用配对码配对」的弹窗里显示，和无线调试首页那个端口不是同一个。",
                    "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (code.Length < 4)
            {
                MessageBox.Show("请输入手机弹窗里的配对码（6 位数字）。", "输入错误", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            PairConnectButton.IsEnabled = false;
            PairStatusTextBlock.Text = "正在配对…";

            try
            {
                var pair = await WirelessAdbScanner.PairAsync(host, pairPort, code);
                if (!pair.Success)
                {
                    PairStatusTextBlock.Text = "配对失败";
                    SetStatus("配对失败：" + FirstLine(pair.Output));
                    MessageBox.Show("配对失败，adb 返回：\n" + pair.Output +
                                    "\n\n常见原因：配对码过期（重开一次配对弹窗）、手机已经离开配对页面、IP:端口 抄错。",
                        "配对失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                PairStatusTextBlock.Text = "配对成功，正在找连接端口…";
                IpTextBox.Text = host;

                // 安卓 11+ 配对后连接端口是随机的，先用 mDNS 找 _adb-tls-connect，
                // 找不到再退回上方填写的端口 / 5555，最后才用扫描兜底。
                var candidates = await WirelessAdbScanner.DiscoverMdnsEndpointsAsync();
                var targets = candidates.Where(x => string.Equals(x.Host, host, StringComparison.OrdinalIgnoreCase)).ToList();

                int fallbackPort = int.TryParse((PortTextBox.Text ?? "").Trim(), out int p) && p > 0 ? p : 5555;
                if (!targets.Any(x => x.Port == fallbackPort))
                {
                    targets.Add(new WirelessAdbEndpoint { Host = host, Port = fallbackPort });
                }

                WirelessAdbEndpoint? connected = null;
                foreach (var target in targets)
                {
                    PairStatusTextBlock.Text = $"正在连接 {target.Endpoint}…";
                    var result = await WirelessAdbScanner.ConnectSingleAsync(host, target.Port, new Progress<string>(SetStatus));
                    if (result.State == "已连接")
                    {
                        connected = result;
                        break;
                    }
                }

                Ui(() => ScanResultListBox.Items.Refresh());

                if (connected != null)
                {
                    Ui(() =>
                    {
                        if (!_scanResults.Any(x => x.Host == connected.Host && x.Port == connected.Port))
                        {
                            _scanResults.Add(connected);
                        }
                        ScanResultListBox.Items.Refresh();
                        ScanResultListBox.SelectedItem = connected;
                        PortTextBox.Text = connected.Port.ToString();
                        PairStatusTextBlock.Text = $"已配对并连接 {connected.Endpoint}";
                    });
                    SetStatus($"配对成功，已连接 {connected.Endpoint}" + (string.IsNullOrEmpty(connected.Model) ? "" : $"（{connected.Model}）"));
                    NotifyOwnerRefreshDeviceList();
                }
                else
                {
                    PairStatusTextBlock.Text = "配对成功，但连接未成功";
                    SetStatus($"配对成功，但连接 {host} 失败：安卓 11+ 的无线调试端口是随机的，请在手机「无线调试」首页看那个 IP:端口，填到上面的“网络调试端口”再点连接。");
                }
            }
            catch (Exception ex)
            {
                PairStatusTextBlock.Text = "配对出错";
                SetStatus("配对出错：" + ex.Message);
            }
            finally
            {
                Ui(() => PairConnectButton.IsEnabled = true);
            }
        }

        private static bool TryParseHostPort(string text, out string host, out int port)
        {
            host = "";
            port = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            text = text.Trim();
            int colon = text.LastIndexOf(':');
            if (colon <= 0 || colon == text.Length - 1)
            {
                return false;
            }

            host = text.Substring(0, colon).Trim();
            return IPAddress.TryParse(host, out _) && int.TryParse(text.Substring(colon + 1), out port) && port > 0 && port <= 65535;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return "（adb 无输出）";
            }

            foreach (var line in text.Split('\n'))
            {
                if (line.Trim().Length > 0)
                {
                    return line.Trim();
                }
            }

            return text.Trim();
        }

        private void SetScanningUi(bool running)
        {
            ScanLanButton.IsEnabled = !running;
            ScanAndConnectButton.IsEnabled = !running;
            CancelScanButton.IsEnabled = running;
            AutoScanOnOpenCheckBox.IsEnabled = !running;
            AutoConnectAfterScanCheckBox.IsEnabled = !running;
            PairConnectButton.IsEnabled = !running;

            if (running)
            {
                ConnectSelectedButton.IsEnabled = false;
                DisconnectSelectedButton.IsEnabled = false;
            }
        }

        /// <summary>后台线程安全地更新状态文字。</summary>
        private void SetStatus(string text)
        {
            Ui(() => ScanProgressTextBlock.Text = text);
        }

        /// <summary>后台线程安全地操作界面控件。</summary>
        private void Ui(Action action)
        {
            try
            {
                if (Dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.Invoke(action);
                }
            }
            catch (Exception)
            {
                // 窗口已关闭时忽略界面更新
            }
        }

        /// <summary>无线连接成功后让主窗口立刻重新枚举设备，不必等轮询。</summary>
        private void NotifyOwnerRefreshDeviceList()
        {
            try
            {
                if (Owner is WpfApp1.MainWindow mainWindow)
                {
                    mainWindow.RefreshDeviceDetectionAfterWirelessConnect();
                }
            }
            catch
            {
            }
        }


    }
}
