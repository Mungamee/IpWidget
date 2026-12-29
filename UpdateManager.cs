using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace IpWidget
{
    public class UpdateManager
    {
        private const string GITHUB_REPO = "Nungamet/IpWidget";
        private const string GITHUB_API_URL = "https://api.github.com/repos/{0}/releases/latest";
        private const string APP_EXE_NAME = "IpWidget.exe";

        // Один HttpClient на всё приложение (сокет-экзостин + лимит GitHub API)
        private static readonly HttpClient httpClient = CreateHttpClient();

        private bool updateInProgress;
        private (bool hasUpdate, string latestVersion, string downloadUrl, string message)? cachedInfo;
        private DateTime cacheTimeUtc = DateTime.MinValue;

        /// <summary>Версия берётся из сборки, а не из константы.</summary>
        public string CurrentVersion { get; }

        public string LatestVersion { get; private set; } = "";
        public string ReleaseUrl { get; private set; } = $"https://github.com/{GITHUB_REPO}/releases/latest";

        public UpdateManager()
        {
            CurrentVersion = ReadCurrentVersion();
            Debug.WriteLine("=== UpdateManager ===");
            Debug.WriteLine($"Текущая версия: {CurrentVersion}");
            Debug.WriteLine("=====================");
        }

        private static string ReadCurrentVersion()
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);
            return $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("User-Agent", "IpWidget-Updater");
            client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
            return client;
        }

        // ============================================================
        //  ПРОВЕРКА (без единого MessageBox — диалоги показывает MainWindow)
        // ============================================================

        /// <summary>Только проверка. Бросает исключение при ошибке сети/API.</summary>
        public async Task<bool> CheckForUpdatesAsync()
        {
            var info = await CheckForUpdatesWithInfoAsync();
            cachedInfo = info;
            cacheTimeUtc = DateTime.UtcNow;
            return info.hasUpdate;
        }

        public async Task<(bool hasUpdate, string latestVersion, string downloadUrl, string message)> CheckForUpdatesWithInfoAsync()
        {
            var url = string.Format(GITHUB_API_URL, GITHUB_REPO);

            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);

            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException($"В репозитории {GITHUB_REPO} пока нет опубликованных релизов.");

            if (response.StatusCode == HttpStatusCode.Forbidden || (int)response.StatusCode == 429)
                throw new InvalidOperationException("Превышен лимит запросов к GitHub API (60 в час без авторизации). Попробуйте позже.");

            response.EnsureSuccessStatusCode();

            string body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);   // using — обязательно
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tagName))
                throw new InvalidOperationException("GitHub не вернул номер версии (tag_name).");

            if (root.TryGetProperty("html_url", out var htmlUrl))
                ReleaseUrl = htmlUrl.GetString() ?? ReleaseUrl;

            Debug.WriteLine($"Тег на GitHub: {tagName}");

            Version latest = ParseVersion(tagName);
            Version current = ParseVersion(CurrentVersion);
            bool hasUpdate = latest > current;

            LatestVersion = FormatVersion(latest);

            Debug.WriteLine($"Сравнение: {FormatVersion(current)} vs {FormatVersion(latest)} → {hasUpdate}");

            string downloadUrl = FindZipAsset(root);

            if (hasUpdate && string.IsNullOrEmpty(downloadUrl))
                throw new InvalidOperationException(
                    $"В релизе {tagName} нет ZIP-архива.\n\nСкачайте вручную:\n{ReleaseUrl}");

            string message = hasUpdate
                ? $"Доступна версия {LatestVersion}"
                : "Установлена последняя версия";

            return (hasUpdate, LatestVersion, downloadUrl, message);
        }

        private string FindZipAsset(JsonElement root)
        {
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return "";

            string? fallback = null;

            foreach (var asset in assets.EnumerateArray())
            {
                string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

                string link = asset.TryGetProperty("browser_download_url", out var b) ? b.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(link)) continue;

                if (name.Contains("ipwidget", StringComparison.OrdinalIgnoreCase))
                {
                    Debug.WriteLine($"Найден ZIP: {name}");
                    return link;
                }

                fallback ??= link;
            }

            if (fallback != null) Debug.WriteLine("Взят первый попавшийся ZIP-архив релиза.");
            return fallback ?? "";
        }

        // ============================================================
        //  СКАЧИВАНИЕ И УСТАНОВКА
        // ============================================================

        public async Task<bool> DownloadAndUpdateAsync()
        {
            if (updateInProgress) return false;
            updateInProgress = true;

            string zipFilePath = "";
            string extractPath = "";

            try
            {
                // Повторный запрос к API не делаем, если проверка была меньше 2 минут назад
                var info = cachedInfo.HasValue && (DateTime.UtcNow - cacheTimeUtc).TotalMinutes < 2
                    ? cachedInfo.Value
                    : await CheckForUpdatesWithInfoAsync();

                if (!info.hasUpdate)
                {
                    MessageBox.Show("Обновление не требуется", "Информация",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return false;
                }

                string currentExePath = GetCurrentExePath();
                string targetDir = Path.GetDirectoryName(currentExePath)
                    ?? throw new InvalidOperationException("Не удалось определить папку приложения.");

                EnsureDirectoryWritable(targetDir);

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                zipFilePath = Path.Combine(Path.GetTempPath(), $"IpWidget-{info.latestVersion}-{stamp}.zip");
                extractPath = Path.Combine(Path.GetTempPath(), $"IpWidget_Update_{stamp}");

                Mouse.OverrideCursor = Cursors.Wait;
                await DownloadFileAsync(info.downloadUrl, zipFilePath);
                Mouse.OverrideCursor = null;

                ValidateZip(zipFilePath);

                string newExePath = ExtractAndFindExe(zipFilePath, extractPath, Path.GetFileName(currentExePath));
                string sourceDir = Path.GetDirectoryName(newExePath)
                    ?? throw new InvalidOperationException("Не удалось определить папку с новой версией.");

                return CreateUpdateBatch(sourceDir, extractPath, zipFilePath, targetDir, currentExePath, info.latestVersion, stamp);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Ошибка обновления: {ex}");
                MessageBox.Show($"Ошибка обновления: {ex.Message}", "Ошибка",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                Mouse.OverrideCursor = null;
                updateInProgress = false;
            }
        }

        private static string GetCurrentExePath()
        {
            // Environment.ProcessPath корректно работает и для single-file publish (.NET 6+)
            string? path = Environment.ProcessPath;
            if (string.IsNullOrEmpty(path))
                path = Process.GetCurrentProcess().MainModule?.FileName;

            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Не удалось определить путь к exe-файлу приложения.");

            return path;
        }

        private static void EnsureDirectoryWritable(string dir)
        {
            string probe = Path.Combine(dir, $".ipwidget_write_test_{Guid.NewGuid():N}");
            try
            {
                File.WriteAllText(probe, "test");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Нет прав на запись в папку приложения:\n{dir}\n\n" +
                    $"Запустите IpWidget от имени администратора или перенесите его в папку пользователя.\n({ex.Message})");
            }
        }

        private async Task DownloadFileAsync(string url, string filePath)
        {
            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            using var responseStream = await response.Content.ReadAsStreamAsync();
            using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            await responseStream.CopyToAsync(fileStream);
            await fileStream.FlushAsync();
        }

        private static void ValidateZip(string zipFilePath)
        {
            var fi = new FileInfo(zipFilePath);
            if (!fi.Exists || fi.Length == 0)
                throw new InvalidOperationException("Скачанный файл пуст.");

            using var fs = File.OpenRead(zipFilePath);
            int b1 = fs.ReadByte();
            int b2 = fs.ReadByte();
            if (b1 != 'P' || b2 != 'K')
                throw new InvalidOperationException("Скачанный файл не является ZIP-архивом (возможно, пришла HTML-страница ошибки).");
        }

        private string ExtractAndFindExe(string zipFilePath, string extractPath, string expectedExeName)
        {
            if (Directory.Exists(extractPath)) Directory.Delete(extractPath, true);
            Directory.CreateDirectory(extractPath);

            ZipFile.ExtractToDirectory(zipFilePath, extractPath, true);

            var exeFiles = Directory.GetFiles(extractPath, "*.exe", SearchOption.AllDirectories);
            if (exeFiles.Length == 0)
            {
                ShowDebugInfo(extractPath);
                throw new InvalidOperationException("В архиве не найдено ни одного .exe файла.");
            }

            // Ищем именно наш exe, а не createdump.exe / сторонние утилиты
            string? match =
                exeFiles.FirstOrDefault(f => string.Equals(Path.GetFileName(f), expectedExeName, StringComparison.OrdinalIgnoreCase))
                ?? exeFiles.FirstOrDefault(f => string.Equals(Path.GetFileName(f), APP_EXE_NAME, StringComparison.OrdinalIgnoreCase))
                ?? (exeFiles.Length == 1 ? exeFiles[0] : null);

            if (match == null)
            {
                ShowDebugInfo(extractPath);
                throw new InvalidOperationException($"В архиве не найден {expectedExeName}.");
            }

            Debug.WriteLine($"Новый exe: {match}");
            return match;
        }

        private bool CreateUpdateBatch(string sourceDir, string extractPath, string zipFilePath,
                                       string targetDir, string exePath, string version, string stamp)
        {
            try
            {
                int pid = Environment.ProcessId;
                string backupDir = Path.Combine(Path.GetTempPath(), $"IpWidget_Backup_{stamp}");
                string batPath = Path.Combine(Path.GetTempPath(), $"update_ipwidget_{stamp}.bat");

                // ВАЖНО: %WAIT_COUNT% и %~f0 — это переменные cmd, не интерполяция C#
                string batContent = $@"@echo off
chcp 65001 >nul
title Обновление IP Widget до {version}
echo ============================================
echo   Обновление IP Widget до версии {version}
echo   Не закрывайте это окно.
echo ============================================
echo.

taskkill /f /pid {pid} >nul 2>&1

set /a WAIT_COUNT=0
:wait_exit
tasklist /fi ""PID eq {pid}"" 2>nul | find "" {pid} "" >nul
if errorlevel 1 goto do_backup
set /a WAIT_COUNT+=1
if %WAIT_COUNT% GEQ 20 goto do_backup
timeout /t 1 /nobreak >nul
goto wait_exit

:do_backup
echo [1/3] Резервная копия текущей версии...
if not exist ""{backupDir}"" mkdir ""{backupDir}"" >nul 2>&1
xcopy ""{targetDir}\*"" ""{backupDir}"" /E /Y /I /Q /H >nul

echo [2/3] Копирование новых файлов...
xcopy ""{sourceDir}\*"" ""{targetDir}"" /E /Y /I /Q /H >nul
if errorlevel 1 goto rollback

echo [3/3] Запуск приложения...
start """" ""{exePath}""
timeout /t 3 /nobreak >nul

rmdir /s /q ""{extractPath}"" >nul 2>&1
rmdir /s /q ""{backupDir}"" >nul 2>&1
del /f /q ""{zipFilePath}"" >nul 2>&1
del /f /q ""%~f0"" >nul 2>&1
exit /b 0

:rollback
echo.
echo ОШИБКА копирования. Восстановление прежней версии...
xcopy ""{backupDir}\*"" ""{targetDir}"" /E /Y /I /Q /H >nul
start """" ""{exePath}""
echo.
pause
del /f /q ""%~f0"" >nul 2>&1
exit /b 1
";

                // UTF-8 БЕЗ BOM: с BOM cmd ломается на первой строке ('∩╗┐@echo' is not recognized)
                File.WriteAllText(batPath, batContent, new UTF8Encoding(false));

                Process.Start(new ProcessStartInfo
                {
                    FileName = batPath,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal, // видно прогресс и текст ошибки при откате
                    WorkingDirectory = Path.GetTempPath()
                });

                if (Application.Current != null)
                    Application.Current.Shutdown();   // корректно сохранит настройки через Closed
                else
                    Environment.Exit(0);

                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка создания скрипта обновления: {ex.Message}", "Ошибка",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private void ShowDebugInfo(string extractPath)
        {
            try
            {
                var allFiles = Directory.GetFiles(extractPath, "*.*", SearchOption.AllDirectories);
                var fileList = string.Join("\n", allFiles.Take(40).Select(Path.GetFileName));
                if (allFiles.Length > 40) fileList += $"\n... и ещё {allFiles.Length - 40} файлов";

                MessageBox.Show($"Содержимое архива:\n{fileList}", "Отладка",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Ошибка анализа архива: {ex.Message}");
            }
        }

        // ============================================================
        //  ВЕРСИИ: System.Version вместо ручного сравнения массивов
        // ============================================================

        private static Version ParseVersion(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new Version(0, 0, 0, 0);

            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);

            // отбрасываем суффиксы prerelease: 2.4.0-beta → 2.4.0
            int cut = s.IndexOfAny(new[] { '-', '+' });
            if (cut >= 0) s = s.Substring(0, cut);

            s = Regex.Replace(s, @"[^\d.]", "");

            var parts = s.Split('.')
                         .Where(p => p.Length > 0)
                         .Take(4)
                         .Select(p => int.TryParse(p, out int n) && n >= 0 ? n : 0)
                         .ToList();

            while (parts.Count < 4) parts.Add(0);

            return new Version(parts[0], parts[1], parts[2], parts[3]);
        }

        private static string FormatVersion(Version v) => $"{v.Major}.{v.Minor}.{v.Build}";
    }
}