using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace IpWidget
{
    public partial class MainWindow : Window
    {
        private readonly double defaultWidth = 300;
        private readonly double defaultHeight = 80;
        private readonly DispatcherTimer updateTimer = new DispatcherTimer();
        private readonly DispatcherTimer saveTimer = new DispatcherTimer();
        private static readonly HttpClient httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        private Forms.NotifyIcon? notifyIcon;
        private const string RUN_KEY = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private readonly string appName = "IpWidget";

        private bool isAutoFont = true;
        private double customFontSize = 16;
        private bool isLocked = false;
        private AppSettings settings;
        private bool showExternalNow = true;

        private int resetHotKeyId = -1;

        private string lastExternalIp = "Не определён";
        private string lastCountryCode = "";
        private string lastCity = "";
        private string lastIsp = "";

        private string lastErrorMessage = string.Empty;
        private MenuItem? showErrorItem;

        public MainWindow()
        {
            InitializeComponent();
            settings = AppSettings.Load();

            // Если виджет за пределами экрана, возвращаем в стандартное положение
            if (IsOutOfScreen(settings.Left, settings.Top, settings.Width, settings.Height))
            {
                settings.Left = 100;
                settings.Top = 100;
                settings.Save();
            }

            this.Left = settings.Left;
            this.Top = settings.Top;
            this.Width = settings.Width;
            this.Height = settings.Height;
            this.Topmost = settings.TopMost;
            this.ShowInTaskbar = settings.ShowInTaskbar;
            isLocked = settings.IsLocked;
            isAutoFont = settings.IsAutoFont;
            customFontSize = settings.CustomFontSize;

            // Уголок ресайза скрыт, если виджет закреплён
            ResizeGripThumb.Visibility = isLocked ? Visibility.Collapsed : Visibility.Visible;

            InitializeTrayIcon();
            CreateContextMenu();
            LoadIpInfo();
            MakeWindowDraggable();
            StartUpdateTimer();

            // Отложенная запись настроек (чтобы не писать JSON на каждый пиксель ресайза)
            saveTimer.Interval = TimeSpan.FromMilliseconds(400);
            saveTimer.Tick += (s, e) => { saveTimer.Stop(); settings.Save(); };

            this.SizeChanged += (s, e) => { AdjustFontSize(); SaveSettings(); };
            this.LocationChanged += (s, e) => { KeepInsideScreen(); SaveSettings(); };
            this.Closed += (s, e) => { SaveSettingsNow(); Cleanup(); };
        }

        // HWND гарантированно существует только здесь — поэтому регистрация хоткея тут,
        // а не в конструкторе
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            HotKeyManager.Initialize(this);
            HotKeyManager.HotKeyPressed += OnHotKeyPressed;

            resetHotKeyId = HotKeyManager.Register(Key.R, ModifierKeys.Control | ModifierKeys.Shift);
            if (resetHotKeyId == -1)
            {
                Debug.WriteLine("Не удалось зарегистрировать Ctrl+Shift+R — комбинация занята другим приложением.");
            }
        }

        private void OnHotKeyPressed(object? sender, HotKeyEventArgs e)
        {
            if (e.Id == resetHotKeyId)
            {
                ReturnToDefaultPosition();
            }
        }

        private void InitializeTrayIcon()
        {
            notifyIcon = new Forms.NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application,
                Text = "IP Widget - Загрузка...",
                Visible = settings.ShowTrayIcon
            };

            notifyIcon.DoubleClick += (s, e) =>
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
            };

            var trayMenu = new Forms.ContextMenuStrip();

            var showMenuItem = new Forms.ToolStripMenuItem("Показать виджет");
            showMenuItem.Click += (s, e) =>
            {
                this.Show();
                this.WindowState = WindowState.Normal;
                this.Activate();
            };

            var returnToDefaultMenuItem = new Forms.ToolStripMenuItem("Вернуть в стандартное положение (Ctrl+Shift+R)");
            returnToDefaultMenuItem.Click += (s, e) => ReturnToDefaultPosition();

            var exitMenuItem = new Forms.ToolStripMenuItem("Выход");
            exitMenuItem.Click += (s, e) => this.Close();

            trayMenu.Items.Add(showMenuItem);
            trayMenu.Items.Add(returnToDefaultMenuItem);
            trayMenu.Items.Add(new Forms.ToolStripSeparator());
            trayMenu.Items.Add(exitMenuItem);

            notifyIcon.ContextMenuStrip = trayMenu;
        }

        private bool IsOutOfScreen(double left, double top, double width, double height)
        {
            var screen = SystemParameters.WorkArea;
            return left + width < screen.Left || left > screen.Right || top + height < screen.Top || top > screen.Bottom;
        }

        private void ReturnToDefaultPosition()
        {
            this.Left = 100;
            this.Top = 100;
            this.Width = defaultWidth;
            this.Height = defaultHeight;

            KeepInsideScreen();
            SaveSettings();

            if (notifyIcon != null && settings.ShowTrayIcon)
            {
                notifyIcon.ShowBalloonTip(2000, "IP Widget", "Виджет возвращён в стандартное положение", Forms.ToolTipIcon.Info);
            }
        }

        private void StartUpdateTimer()
        {
            updateTimer.Interval = TimeSpan.FromSeconds(10);
            updateTimer.Tick += (s, e) => LoadIpInfo();
            updateTimer.Start();
        }

        private async void LoadIpInfo()
        {
            try
            {
                string ip = "Не найден";
                string extra = "";

                if (settings.ShowBoth)
                {
                    showExternalNow = !showExternalNow;
                }
                else if (settings.ShowExternal)
                {
                    showExternalNow = true;
                }
                else if (settings.ShowLocal)
                {
                    showExternalNow = false;
                }
                else
                {
                    settings.ShowBoth = true;
                    showExternalNow = true;
                }

                if (showExternalNow)
                {
                    string apiUrl = "http://ip-api.com/json/";
                    string response = await httpClient.GetStringAsync(apiUrl);

                    if (!string.IsNullOrEmpty(response))
                    {
                        using var doc = JsonDocument.Parse(response);
                        var json = doc.RootElement;

                        if (json.TryGetProperty("status", out var status) && status.GetString() == "fail")
                        {
                            string failMsg = json.TryGetProperty("message", out var msg) ? msg.GetString() ?? "Неизвестная ошибка API" : "Ошибка API";
                            throw new Exception($"API вернул ошибку: {failMsg}");
                        }

                        ip = json.TryGetProperty("query", out var q) ? q.GetString() ?? "Не найден" : "Не найден";
                        extra = json.TryGetProperty("countryCode", out var cc) ? cc.GetString() ?? "" : "";
                        lastCity = json.TryGetProperty("city", out var city) ? city.GetString() ?? "" : "";
                        lastIsp = json.TryGetProperty("isp", out var isp) ? isp.GetString() ?? "" : "";

                        lastExternalIp = ip;
                        lastCountryCode = extra;
                    }
                }
                else
                {
                    ip = GetLocalIp();
                    extra = "LAN";
                }

                lastErrorMessage = string.Empty;
                if (showErrorItem != null) showErrorItem.Visibility = Visibility.Collapsed;

                string displayText = $"{ip} - {extra}";

                if (IpInfoText != null)
                {
                    IpInfoText.Text = displayText;
                    IpInfoText.ToolTip = showExternalNow && !string.IsNullOrEmpty(lastIsp)
                        ? $"Город: {lastCity}\nПровайдер: {lastIsp}"
                        : "Локальный IP-адрес";
                    AdjustFontSize();
                }

                if (notifyIcon != null)
                {
                    notifyIcon.Text = $"IP Widget: {displayText}";
                }
            }
            catch (Exception ex)
            {
                lastErrorMessage = ex.InnerException != null
                    ? $"{ex.Message} ({ex.InnerException.Message})"
                    : ex.Message;

                if (showErrorItem != null) showErrorItem.Visibility = Visibility.Visible;

                if (IpInfoText != null)
                {
                    IpInfoText.Text = "Ошибка загрузки IP";
                    IpInfoText.ToolTip = $"Причина ошибки (нажмите ПКМ для подробностей):\n{lastErrorMessage}";
                    AdjustFontSize();
                }

                if (notifyIcon != null)
                {
                    notifyIcon.Text = "IP Widget: Ошибка загрузки IP";
                }
            }
        }

        private void AdjustFontSize()
        {
            if (IpInfoText == null) return;

            if (isAutoFont)
            {
                double newSize = Math.Max(12, this.ActualWidth / 15);
                if (Math.Abs(IpInfoText.FontSize - newSize) > 0.1)
                    IpInfoText.FontSize = newSize;
            }
            else
            {
                IpInfoText.FontSize = customFontSize;
            }
        }

        private void KeepInsideScreen()
        {
            if (settings.AllowOutOfScreen) return;

            var screen = SystemParameters.WorkArea;
            if (Left < screen.Left) Left = screen.Left;
            if (Top < screen.Top) Top = screen.Top;
            if (Left + Width > screen.Right) Left = screen.Right - Width;
            if (Top + Height > screen.Bottom) Top = screen.Bottom - Height;
        }

        private void CreateContextMenu()
        {
            ContextMenu menu = new ContextMenu();

            MenuItem resetSize = new MenuItem { Header = "Вернуть стандартный размер" };
            resetSize.Click += (s, e) => { this.Width = defaultWidth; this.Height = defaultHeight; SaveSettings(); };

            MenuItem returnToDefaultItem = new MenuItem { Header = "Вернуть в стандартное положение (Ctrl+Shift+R)" };
            returnToDefaultItem.Click += (s, e) => ReturnToDefaultPosition();

            MenuItem autostartItem = new MenuItem { Header = "Автозапуск", IsCheckable = true, IsChecked = IsAutostartEnabled() };
            autostartItem.Click += (s, e) =>
            {
                if (autostartItem.IsChecked) EnableAutostart(); else DisableAutostart();
                settings.IsAutostart = autostartItem.IsChecked;
                SaveSettings();
            };

            MenuItem topMostItem = new MenuItem { Header = "Поверх всех окон", IsCheckable = true, IsChecked = this.Topmost };
            topMostItem.Click += (s, e) => { this.Topmost = topMostItem.IsChecked; SaveSettings(); };

            MenuItem lockItem = new MenuItem { Header = isLocked ? "Открепить" : "Закрепить" };
            lockItem.Click += (s, e) =>
            {
                isLocked = !isLocked;
                lockItem.Header = isLocked ? "Открепить" : "Закрепить";
                ResizeGripThumb.Visibility = isLocked ? Visibility.Collapsed : Visibility.Visible;
                SaveSettings();
            };

            MenuItem taskbarItem = new MenuItem { Header = "Показывать в панели задач", IsCheckable = true, IsChecked = settings.ShowInTaskbar };
            taskbarItem.Click += (s, e) =>
            {
                settings.ShowInTaskbar = taskbarItem.IsChecked;
                this.ShowInTaskbar = settings.ShowInTaskbar;
                SaveSettings();
            };

            MenuItem trayIconItem = new MenuItem { Header = "Показывать в трее", IsCheckable = true, IsChecked = settings.ShowTrayIcon };
            trayIconItem.Click += (s, e) =>
            {
                settings.ShowTrayIcon = trayIconItem.IsChecked;
                if (notifyIcon != null) notifyIcon.Visible = settings.ShowTrayIcon;
                SaveSettings();
            };

            AddFontSizeMenu(menu);

            MenuItem bothItem = new MenuItem { Header = "Переключаться между IP", IsCheckable = true, IsChecked = settings.ShowBoth };
            MenuItem externalItem = new MenuItem { Header = "Только внешний IP", IsCheckable = true, IsChecked = settings.ShowExternal };
            MenuItem localItem = new MenuItem { Header = "Только LAN IP", IsCheckable = true, IsChecked = settings.ShowLocal };

            bothItem.Click += (s, e) =>
            {
                settings.ShowBoth = bothItem.IsChecked;
                if (settings.ShowBoth) { settings.ShowExternal = false; settings.ShowLocal = false; }
                SaveSettings();
                UpdateIpDisplayMenuItems(externalItem, localItem, bothItem);
                LoadIpInfo();
            };

            externalItem.Click += (s, e) =>
            {
                settings.ShowExternal = externalItem.IsChecked;
                if (settings.ShowExternal) { settings.ShowBoth = false; settings.ShowLocal = false; }
                SaveSettings();
                UpdateIpDisplayMenuItems(externalItem, localItem, bothItem);
                LoadIpInfo();
            };

            localItem.Click += (s, e) =>
            {
                settings.ShowLocal = localItem.IsChecked;
                if (settings.ShowLocal) { settings.ShowBoth = false; settings.ShowExternal = false; }
                SaveSettings();
                UpdateIpDisplayMenuItems(externalItem, localItem, bothItem);
                LoadIpInfo();
            };

            showErrorItem = new MenuItem
            {
                Header = "Показать текст ошибки",
                Visibility = Visibility.Collapsed
            };
            showErrorItem.Click += (s, e) =>
            {
                if (!string.IsNullOrEmpty(lastErrorMessage))
                {
                    MessageBox.Show(
                        $"Не удалось получить IP-адрес.\n\nПодробности:\n{lastErrorMessage}",
                        "Ошибка сети",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            };

            MenuItem copyItem = new MenuItem { Header = "Скопировать IP" };
            copyItem.Click += (s, e) =>
            {
                string? text = IpInfoText?.Text;
                if (!string.IsNullOrEmpty(text))
                {
                    string ipPart = text.Split('-')[0].Trim();
                    try { Clipboard.SetText(ipPart); }
                    catch (Exception ex) { Debug.WriteLine($"Clipboard: {ex.Message}"); }
                }
            };

            MenuItem reportItem = new MenuItem { Header = "Отчёт о сети" };
            reportItem.Click += (s, e) => SaveNetworkReport();

            MenuItem updateItem = new MenuItem { Header = "Проверить обновления" };
            updateItem.Click += async (s, e) => await CheckForUpdatesManual();

            MenuItem versionItem = new MenuItem { Header = $"Версия: {GetCurrentVersion()}", IsEnabled = false };

            MenuItem closeItem = new MenuItem { Header = "Убрать виджет" };
            closeItem.Click += (s, e) => this.Close();

            MenuItem githubItem = new MenuItem { Header = "GitHub" };
            githubItem.Click += (s, e) =>
            {
                try
                {
                    string repoUrl = "https://github.com/Nungamet/IpWidget";
                    Process.Start(new ProcessStartInfo { FileName = repoUrl, UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось открыть ссылку: {ex.Message}");
                }
            };

            menu.Items.Add(resetSize);
            menu.Items.Add(returnToDefaultItem);
            menu.Items.Add(autostartItem);
            menu.Items.Add(topMostItem);
            menu.Items.Add(lockItem);
            menu.Items.Add(taskbarItem);
            menu.Items.Add(trayIconItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(bothItem);
            menu.Items.Add(externalItem);
            menu.Items.Add(localItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(showErrorItem);
            menu.Items.Add(copyItem);
            menu.Items.Add(reportItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(versionItem);
            menu.Items.Add(updateItem);
            menu.Items.Add(githubItem);
            menu.Items.Add(closeItem);

            this.ContextMenu = menu;
        }

        private async Task CheckForUpdatesManual()
        {
            try
            {
                var updateManager = new UpdateManager();
                bool hasUpdate = await updateManager.CheckForUpdatesAsync();

                if (hasUpdate)
                {
                    var result = MessageBox.Show(
                        "Доступна новая версия IP Widget!\n\n" +
                        "Хотите скачать и установить обновление сейчас?\n\n" +
                        "Приложение будет перезапущено автоматически.",
                        "Обновление доступно",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);

                    if (result == MessageBoxResult.Yes)
                    {
                        await updateManager.DownloadAndUpdateAsync();
                    }
                }
                else
                {
                    var currentVersion = GetCurrentVersion();
                    MessageBox.Show(
                        $"У вас установлена последняя версия!\nТекущая версия: {currentVersion}",
                        "Обновление",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка при проверке обновлений: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string GetCurrentVersion()
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return $"{version?.Major}.{version?.Minor}";
        }

        private void UpdateIpDisplayMenuItems(MenuItem externalItem, MenuItem localItem, MenuItem bothItem)
        {
            externalItem.IsChecked = settings.ShowExternal;
            localItem.IsChecked = settings.ShowLocal;
            bothItem.IsChecked = settings.ShowBoth;
        }

        private void AddFontSizeMenu(ContextMenu menu)
        {
            MenuItem fontSizeMenu = new MenuItem { Header = "Размер шрифта" };
            MenuItem autoItem = new MenuItem { Header = "Авто", IsCheckable = true, IsChecked = isAutoFont };

            autoItem.Click += (s, e) =>
            {
                isAutoFont = true;
                UpdateFontSizeMenuItems(fontSizeMenu, autoItem, null);
                AdjustFontSize();
                SaveSettings();
            };

            fontSizeMenu.Items.Add(autoItem);
            fontSizeMenu.Items.Add(new Separator());

            foreach (int size in new int[] { 12, 16, 20, 24, 28, 32 })
            {
                MenuItem sizeItem = new MenuItem
                {
                    Header = size.ToString(),
                    IsCheckable = true,
                    IsChecked = (!isAutoFont && Math.Abs(customFontSize - size) < 0.1)
                };

                sizeItem.Click += (s, e) =>
                {
                    isAutoFont = false;
                    customFontSize = size;
                    UpdateFontSizeMenuItems(fontSizeMenu, null, sizeItem);
                    AdjustFontSize();
                    SaveSettings();
                };

                fontSizeMenu.Items.Add(sizeItem);
            }

            menu.Items.Add(fontSizeMenu);
        }

        private void UpdateFontSizeMenuItems(MenuItem fontSizeMenu, MenuItem? autoItem, MenuItem? selectedSizeItem)
        {
            foreach (var item in fontSizeMenu.Items)
            {
                if (item is MenuItem menuItem)
                {
                    if (autoItem != null && menuItem == autoItem)
                    {
                        menuItem.IsChecked = true;
                    }
                    else if (selectedSizeItem != null && menuItem == selectedSizeItem)
                    {
                        menuItem.IsChecked = true;
                    }
                    else if (menuItem.Header?.ToString() != "Авто")
                    {
                        menuItem.IsChecked = false;
                    }
                }
            }
        }

        private bool IsAutostartEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RUN_KEY, false);
                return key?.GetValue(appName) != null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Реестр (чтение): {ex.Message}");
                return false;
            }
        }

        private void EnableAutostart()
        {
            try
            {
                string? exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RUN_KEY, true);
                    key?.SetValue(appName, $"\"{exePath}\"");
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось включить автозапуск: {ex.Message}");
            }
        }

        private void DisableAutostart()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RUN_KEY, true);
                key?.DeleteValue(appName, false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Реестр (удаление): {ex.Message}");
            }
        }

        private void SaveNetworkReport()
        {
            try
            {
                string filePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "NetworkReport.txt");
                string localIp = GetLocalIp();
                string mac = GetMacAddress();
                string wifi = GetWifiName();
                long pingTime = GetPing("8.8.8.8");

                using StreamWriter sw = new StreamWriter(filePath, false);
                sw.WriteLine("=== ОТЧЁТ О СЕТИ ===");
                sw.WriteLine($"Дата: {DateTime.Now}");
                sw.WriteLine($"Версия IpWidget: {GetCurrentVersion()}");
                sw.WriteLine($"Внешний IP: {lastExternalIp} ({lastCountryCode})");
                if (!string.IsNullOrEmpty(lastCity)) sw.WriteLine($"Город: {lastCity}");
                if (!string.IsNullOrEmpty(lastIsp)) sw.WriteLine($"Провайдер: {lastIsp}");
                sw.WriteLine($"Локальный IP: {localIp}");
                sw.WriteLine($"MAC-адрес: {mac}");
                sw.WriteLine($"Wi-Fi сеть: {wifi}");
                sw.WriteLine($"Ping (8.8.8.8): {pingTime} ms");

                MessageBox.Show($"Отчёт сохранён на рабочем столе:\n{filePath}", "Отчёт о сети", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка создания отчёта: {ex.Message}");
            }
        }

        private string GetLocalIp()
        {
            try
            {
                var activeNic = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(nic => nic.OperationalStatus == OperationalStatus.Up &&
                                  nic.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                  nic.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .OrderByDescending(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                                              nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                    .FirstOrDefault();

                if (activeNic != null)
                {
                    var ipInfo = activeNic.GetIPProperties().UnicastAddresses
                        .FirstOrDefault(ip => ip.Address.AddressFamily == AddressFamily.InterNetwork);
                    if (ipInfo != null)
                        return ipInfo.Address.ToString();
                }

                return Dns.GetHostEntry(Dns.GetHostName())
                    .AddressList
                    .FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x))?
                    .ToString() ?? "Не найден";
            }
            catch
            {
                return "Не найден";
            }
        }

        private string GetMacAddress()
        {
            try
            {
                return NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(nic => nic.OperationalStatus == OperationalStatus.Up &&
                                           nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)?
                    .GetPhysicalAddress().ToString() ?? "Не найден";
            }
            catch
            {
                return "Не найден";
            }
        }

        private string GetWifiName()
        {
            try
            {
                var wifi = NetworkInterface.GetAllNetworkInterfaces()
                    .FirstOrDefault(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && n.OperationalStatus == OperationalStatus.Up);
                return wifi?.Name ?? "Нет Wi-Fi";
            }
            catch
            {
                return "Ошибка";
            }
        }

        private long GetPing(string host)
        {
            try
            {
                using Ping p = new Ping();
                var reply = p.Send(host, 2000);
                return reply.Status == IPStatus.Success ? reply.RoundtripTime : -1;
            }
            catch
            {
                return -1;
            }
        }

        private void MakeWindowDraggable()
        {
            this.MouseLeftButtonDown += (s, e) =>
            {
                if (!isLocked && e.ChangedButton == MouseButton.Left)
                    this.DragMove();
            };
        }

        // Ресайз за уголок: Thumb сам помечает нажатие обработанным,
        // поэтому DragMove окна при этом не срабатывает
        private void ResizeGripThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if (isLocked) return;

            Width = Math.Max(MinWidth, Width + e.HorizontalChange);
            Height = Math.Max(MinHeight, Height + e.VerticalChange);

            KeepInsideScreen();
            // AdjustFontSize() и SaveSettings() отработают через SizeChanged
        }

        private void SyncSettings()
        {
            settings.Left = this.Left;
            settings.Top = this.Top;
            settings.Width = this.Width;
            settings.Height = this.Height;
            settings.TopMost = this.Topmost;
            settings.IsLocked = isLocked;
            settings.IsAutoFont = isAutoFont;
            settings.CustomFontSize = customFontSize;
            settings.ShowInTaskbar = this.ShowInTaskbar;
        }

        private void SaveSettings()
        {
            SyncSettings();
            saveTimer.Stop();
            saveTimer.Start();
        }

        private void SaveSettingsNow()
        {
            saveTimer.Stop();
            SyncSettings();
            settings.Save();
        }

        private void Cleanup()
        {
            updateTimer.Stop();
            saveTimer.Stop();

            HotKeyManager.HotKeyPressed -= OnHotKeyPressed;
            HotKeyManager.Cleanup();
            resetHotKeyId = -1;

            if (notifyIcon != null)
            {
                notifyIcon.Visible = false;
                notifyIcon.Dispose();
                notifyIcon = null;
            }
        }

        protected override void OnStateChanged(EventArgs e)
        {
            if (this.WindowState == WindowState.Minimized && settings.ShowTrayIcon)
            {
                this.Hide();
            }
            base.OnStateChanged(e);
        }
    }

    public class AppSettings
    {
        public double Left { get; set; } = 100;
        public double Top { get; set; } = 100;
        public double Width { get; set; } = 300;
        public double Height { get; set; } = 80;
        public bool IsLocked { get; set; } = false;
        public bool TopMost { get; set; } = true;
        public bool IsAutostart { get; set; } = false;
        public bool IsAutoFont { get; set; } = true;
        public double CustomFontSize { get; set; } = 16;
        public bool ShowExternal { get; set; } = true;
        public bool ShowLocal { get; set; } = false;
        public bool ShowBoth { get; set; } = false;
        public bool AllowOutOfScreen { get; set; } = false;
        public bool ShowInTaskbar { get; set; } = true;
        public bool ShowTrayIcon { get; set; } = true;

        private static string GetPath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "IpWidget");
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.json");
        }

        public void Save()
        {
            try
            {
                string path = GetPath();
                File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Не удалось сохранить настройки: {ex.Message}");
            }
        }

        public static AppSettings Load()
        {
            try
            {
                string path = GetPath();
                if (!File.Exists(path)) return new AppSettings();

                string json = File.ReadAllText(path);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
            catch
            {
                return new AppSettings();
            }
        }
    }
}