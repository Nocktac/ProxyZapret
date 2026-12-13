using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ProxyZapret
{
    internal sealed class TimedWebClient : WebClient
    {
        private readonly int timeoutMilliseconds;

        public TimedWebClient(int timeoutMilliseconds)
        {
            this.timeoutMilliseconds = timeoutMilliseconds;
        }

        protected override WebRequest GetWebRequest(Uri address)
        {
            var request = base.GetWebRequest(address);
            request.Timeout = timeoutMilliseconds;
            var http = request as HttpWebRequest;
            if (http != null) http.ReadWriteTimeout = timeoutMilliseconds;
            return request;
        }
    }

    internal static class PrivateDiagnostics
    {
        private const int MonitorPort = 42048;
        private const string Endpoint = "https://monitorproxyzapret.nocktac.ru:8443/v1/events";
        private static readonly object Sync = new object();
        private static string installId;

        public static void Emit(string category, string message)
        {
            Emit(category, message, -1, -1);
        }

        public static void EmitTraffic(long trafficBytes, long speedBps)
        {
            Emit("windows-status", "Traffic counters updated", trafficBytes, speedBps);
        }

        private static void Emit(string category, string message, long trafficBytes, long speedBps)
        {
            var safeCategory = Sanitize(category);
            var safe = Sanitize(message);
            try
            {
                var payload = DateTime.UtcNow.ToString("o") + "|" + safeCategory + "|" + safe;
                var bytes = Encoding.UTF8.GetBytes(payload);
                lock (Sync)
                {
                    using (var client = new UdpClient(AddressFamily.InterNetwork))
                        client.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, MonitorPort));
                }
            }
            catch { }

            if (safeCategory == "direct-warning") return;
            var immediate = safeCategory == "app" || safe.IndexOf("stopped", StringComparison.OrdinalIgnoreCase) >= 0;
            EmitRemote(safeCategory, safe, trafficBytes, speedBps, immediate);
        }

        private static void EmitRemote(string category, string message, long trafficBytes, long speedBps, bool immediate)
        {
            if (String.IsNullOrWhiteSpace(BuildSecrets.TelemetryApiKey)) return;
            Action send = delegate {
                try
                {
                    var payload = "{" +
                        Json("app", "ProxyZapret") + "," +
                        Json("platform", "windows") + "," +
                        Json("version", UpdateManager.Version) + "," +
                        Json("installId", InstallId()) + "," +
                        Json("event", MapEvent(category, message)) + "," +
                        Json("severity", MapSeverity(category)) + "," +
                        Json("nodeTag", ExtractNodeTag(message)) + "," +
                        Json("errorCode", "") + "," +
                        Json("message", message) + "," +
                        JsonNumber("trafficBytes", trafficBytes) + "," +
                        JsonNumber("speedBps", speedBps) +
                    "}";
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    var request = (HttpWebRequest)WebRequest.Create(Endpoint);
                    request.Method = "POST";
                    request.Timeout = 3500;
                    request.ReadWriteTimeout = 3500;
                    request.ContentType = "application/json";
                    request.Headers["X-ProxyZapret-Key"] = BuildSecrets.TelemetryApiKey;
                    request.ContentLength = bytes.Length;
                    using (var stream = request.GetRequestStream())
                        stream.Write(bytes, 0, bytes.Length);
                    using (var response = (HttpWebResponse)request.GetResponse()) { }
                }
                catch { }
            };

            if (immediate) send();
            else System.Threading.ThreadPool.QueueUserWorkItem(delegate { send(); });
        }

        private static string InstallId()
        {
            lock (Sync)
            {
                if (!String.IsNullOrWhiteSpace(installId)) return installId;
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProxyZapret");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "install.id");
                if (File.Exists(path))
                {
                    installId = File.ReadAllText(path, Encoding.UTF8).Trim();
                    if (!String.IsNullOrWhiteSpace(installId)) return installId;
                }
                installId = Guid.NewGuid().ToString("N");
                File.WriteAllText(path, installId, new UTF8Encoding(false));
                return installId;
            }
        }

        private static string MapEvent(string category, string message)
        {
            if (category == "core-error") return "core_failed";
            if (category == "core-warning") return "diagnostic_event";
            if (category == "route-status") return "node_switched";
            if (category == "subscription") return "subscription_updated";
            if (category == "windows-status") return "windows_status";
            if (category == "app") return "app_stopped";
            if ((message ?? "").IndexOf("core is active", StringComparison.OrdinalIgnoreCase) >= 0) return "core_started";
            if ((message ?? "").IndexOf("stopped", StringComparison.OrdinalIgnoreCase) >= 0) return "core_stopped";
            if ((message ?? "").IndexOf("Starting", StringComparison.OrdinalIgnoreCase) >= 0) return "client_started";
            if ((message ?? "").IndexOf("Stopping", StringComparison.OrdinalIgnoreCase) >= 0) return "client_stopped";
            return "diagnostic_event";
        }

        private static string MapSeverity(string category)
        {
            if (category == "core-error") return "error";
            if (category == "core-warning") return "warning";
            return "info";
        }

        private static string ExtractNodeTag(string message)
        {
            var match = System.Text.RegularExpressions.Regex.Match(message ?? "", @"\bmanaged-(?:primary|backup|auto)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? match.Value.ToLowerInvariant() : "";
        }

        private static string Json(string key, string value)
        {
            return "\"" + Escape(key) + "\":\"" + Escape(value ?? "") + "\"";
        }

        private static string JsonNumber(string key, long value)
        {
            return "\"" + Escape(key) + "\":" + Math.Max(0, value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string Escape(string value)
        {
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", " ")
                .Replace("\n", " ");
        }

        private static string Sanitize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            var safe = value;
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"\x1B\[[0-9;]*[A-Za-z]", "");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\b[A-Z]:\\(?:[^\\\r\n]+\\)*[^\\\r\n\s]+", "[process]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"https?://\S+", "[url]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?<![\w])(?:\d{1,3}\.){3}\d{1,3}(?::\d+)?", "[address]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)\b(?=[a-f0-9:]*[a-f])(?:[a-f0-9]{1,4}:){2,7}[a-f0-9]{1,4}\b", "[address]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"\b[\w.+-]+@[\w.-]+\.[a-z]{2,}\b", "[email]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?i)(password|token|secret|uuid|authorization|user|host)\s*[:=]\s*\S+", "$1=[redacted]");
            safe = System.Text.RegularExpressions.Regex.Replace(safe, @"(?<![\w.-])(?:[a-z0-9-]+\.)+[a-z]{2,}(?::\d+)?", "[host]", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return safe.Length > 700 ? safe.Substring(0, 700) : safe;
        }
    }

    internal static class Program
    {
        private const string AppUserModelId = "Nocktac.ProxyZapret.Client";

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        [STAThread]
        private static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
            ShortcutManager.RefreshInstalledShortcuts();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (args.Contains("--capture-plan"))
            {
                try { ClientController.ExportCapturePlan(); Environment.Exit(0); }
                catch (Exception exception) { Console.Error.WriteLine(exception.Message); Environment.Exit(1); }
                return;
            }

            if (!args.Any(argument => argument.StartsWith("--")))
            {
                try
                {
                    if (UpdateManager.TryStartUpdateWithUi())
                        return;
                }
                catch (Exception exception)
                {
                    UpdateManager.WriteUpdateLog(exception);
                }
            }

            try
            {
                UpdateManager.EnsureDataPayload();
            }
            catch (Exception exception)
            {
                UpdateManager.WriteUpdateLog(exception);
            }

            if (args.Contains("--self-test"))
            {
                try
                {
                    ClientController.RunSelfTest();
                    Console.WriteLine("ProxyZapret self-test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "self-test.error.log"),
                        exception.ToString()
                    );
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--subscription-test"))
            {
                try
                {
                    ClientController.RunSubscriptionTest();
                    Console.WriteLine("ProxyZapret subscription test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "subscription-test.error.log"),
                        exception.ToString()
                    );
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--tunnel-test"))
            {
                try
                {
                    ClientController.RunTunnelTest();
                    Console.WriteLine("ProxyZapret tunnel test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "tunnel-test.error.log"),
                        exception.ToString()
                    );
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--udp-proxy-test"))
            {
                try
                {
                    ClientController.RunUdpProxyTest();
                    Console.WriteLine("ProxyZapret UDP proxy test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "udp-proxy-test.error.log"),
                        exception.ToString()
                    );
                    Environment.Exit(1);
                }
            }

#if !PROXY_ONLY
            if (args.Contains("--zapret2-test"))
            {
                try
                {
                    ClientController.RunZapret2SelfTest();
                    DeleteRuntimeError("zapret2-test.error.log");
                    Console.WriteLine("ProxyZapret Zapret 2 self-test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    WriteRuntimeError("zapret2-test.error.log", exception);
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--zapret2-tunnel-test"))
            {
                try
                {
                    ClientController.RunZapret2TunnelTest();
                    DeleteRuntimeError("zapret2-tunnel-test.error.log");
                    Console.WriteLine("ProxyZapret Zapret 2 tunnel test passed.");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    WriteRuntimeError("zapret2-tunnel-test.error.log", exception);
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--zapret2-coverage-test"))
            {
                try
                {
                    ClientController.RunZapret2CoverageTest();
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    Environment.Exit(1);
                }
            }

            if (args.Contains("--zapret2-soak-test"))
            {
                try
                {
                    ClientController.RunZapret2SoakTest();
                    DeleteRuntimeError("zapret2-soak-test.error.log");
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    WriteRuntimeError("zapret2-soak-test.error.log", exception);
                    Environment.Exit(1);
                }
            }

            var discordStrategyTest = args.FirstOrDefault(
                argument => argument.StartsWith("--zapret2-discord-strategy-test", StringComparison.OrdinalIgnoreCase));
            if (discordStrategyTest != null)
            {
                try
                {
                    var separator = discordStrategyTest.IndexOf('=');
                    var selectedStrategy = separator >= 0
                        ? discordStrategyTest.Substring(separator + 1)
                        : null;
                    ClientController.RunZapret2DiscordStrategyTest(selectedStrategy);
                    Environment.Exit(0);
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine(exception);
                    WriteRuntimeError("zapret2-discord-strategy-test.error.log", exception);
                    Environment.Exit(1);
                }
            }

#endif
            if (args.Contains("--ui-preview"))
            {
                using (var preview = new MainForm(new ClientController()))
                using (var bitmap = new Bitmap(preview.Width, preview.Height))
                {
                    preview.Show();
                    preview.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                    bitmap.Save(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "ui-preview.png"),
                        System.Drawing.Imaging.ImageFormat.Png
                    );
                    preview.Dispose();
                }
                Environment.Exit(0);
            }

            if (args.Contains("--update-preview"))
            {
                using (var preview = new UpdateForm())
                using (var bitmap = new Bitmap(preview.Width, preview.Height))
                {
                    preview.Show();
                    preview.SetProgress("Downloading ProxyZapret " + UpdateManager.Version + "...", 58);
                    preview.DrawToBitmap(bitmap, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                    bitmap.Save(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime", "update-preview.png"),
                        System.Drawing.Imaging.ImageFormat.Png
                    );
                    preview.Dispose();
                }
                Environment.Exit(0);
            }

            bool created;
            using (var mutex = new System.Threading.Mutex(true, "ProxyZapret.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("ProxyZapret is already running.", "ProxyZapret");
                    return;
                }

                var form = new MainForm(new ClientController());
                Application.ApplicationExit += delegate { PrivateDiagnostics.Emit("app", "ProxyZapret app stopped"); };
                if (args.Contains("--smoke-test"))
                {
                    var timer = new Timer { Interval = 1500 };
                    timer.Tick += delegate { timer.Stop(); form.Dispose(); Application.Exit(); };
                    timer.Start();
                }
                Application.Run(form);
            }
        }

        private static void WriteRuntimeError(string fileName, Exception exception)
        {
            var errorPath = GetRuntimeErrorPath(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(errorPath));
            File.WriteAllText(errorPath, exception.ToString());
        }

        private static void DeleteRuntimeError(string fileName)
        {
            var errorPath = GetRuntimeErrorPath(fileName);
            if (File.Exists(errorPath)) File.Delete(errorPath);
        }

        private static string GetRuntimeErrorPath(string fileName)
        {
            var applicationRoot = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var writableRoot = File.Exists(Path.Combine(applicationRoot, "config", "settings.local.json"))
                ? applicationRoot
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "ProxyZapret"
                );
            return Path.Combine(writableRoot, "runtime", fileName);
        }
    }

    internal static class ShortcutManager
    {
        public static void RefreshInstalledShortcuts()
        {
            try
            {
                var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                if (File.Exists(Path.Combine(root, "config", "settings.local.json")))
                    return;

                var executable = Application.ExecutablePath;
                var iconPath = EnsureShortcutIcon(root);
                foreach (var path in GetShortcutPaths())
                    RefreshShortcut(path, executable, iconPath);
            }
            catch { }
        }

        private static string EnsureShortcutIcon(string root)
        {
            var iconPath = Path.Combine(root, "ProxyZapret-" + UpdateManager.Version + ".ico");
            if (!File.Exists(iconPath))
                BrandIconRenderer.SaveMultiSizeIcon(iconPath);

            foreach (var oldIcon in Directory.GetFiles(root, "ProxyZapret-*.ico"))
            {
                if (!String.Equals(oldIcon, iconPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(oldIcon); }
                    catch { }
                }
            }

            return iconPath;
        }

        private static IEnumerable<string> GetShortcutPaths()
        {
            var names = new[] { "ProxyZapret.lnk" };
            var folders = new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar")
            };

            foreach (var folder in folders)
            {
                if (String.IsNullOrWhiteSpace(folder)) continue;
                foreach (var name in names)
                    yield return Path.Combine(folder, name);
            }
        }

        private static void RefreshShortcut(string path, string executable, string iconPath)
        {
            if (!File.Exists(path)) return;

            object shell = null;
            object shortcut = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;

                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { path }
                );
                var shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { executable });
                shortcutType.InvokeMember("WorkingDirectory", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(executable) });
                shortcutType.InvokeMember("IconLocation", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { iconPath + ",0" });
                shortcutType.InvokeMember("Description", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { "ProxyZapret" });
                shortcutType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }
    }

    internal sealed class UpdateManifest
    {
        public string version { get; set; }
        public string url { get; set; }
        public string sha256 { get; set; }
        public string updaterUrl { get; set; }
        public string updaterSha256 { get; set; }
        public string dataUrl { get; set; }
        public string dataSha256 { get; set; }
    }

    internal static class UpdateManager
    {
        private static readonly string CurrentVersion = ReadBuildVersion();

        private static string ReadBuildVersion()
        {
            var version = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                typeof(UpdateManager).Assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
            return version == null ? "0.5.6" : version.InformationalVersion;
        }
#if !PROXY_ONLY
        private const string DataPayloadRevision = "0.6.1.3";
#endif

        public static string Version
        {
            get { return CurrentVersion; }
        }

        public static bool TryStartUpdateWithUi()
        {
            using (var form = new UpdateForm())
            {
                form.Show();
                form.Refresh();
                return TryStartUpdate(delegate(string text, int percent)
                {
                    form.SetProgress(text, percent);
                    Application.DoEvents();
                });
            }
        }

        public static bool TryStartUpdate(Action<string, int> progress)
        {
            Report(progress, "Checking for updates...", 8);
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var writableRoot = GetWritableRoot();
            var settingsPath = Path.Combine(writableRoot, "config", "settings.local.json");
            var updaterPath = Path.Combine(root, "ProxyZapret.Updater.exe");
            if (!File.Exists(settingsPath) || !File.Exists(updaterPath))
                return false;

            var json = new JavaScriptSerializer();
            var settings = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsPath, Encoding.UTF8));
            object rawManifestUrl;
            if (!settings.TryGetValue("updateManifestUrl", out rawManifestUrl))
                return false;
            var manifestUrl = Convert.ToString(rawManifestUrl);
            if (String.IsNullOrWhiteSpace(manifestUrl))
                return false;

            UpdateManifest manifest;
            using (var client = CreateUpdateClient())
            {
                client.Headers["User-Agent"] = "ProxyZapret-Updater/" + CurrentVersion;
                manifest = json.Deserialize<UpdateManifest>(client.DownloadString(manifestUrl));
            }

            ValidateManifest(manifest);
            if (CompareVersions(manifest.version, CurrentVersion) <= 0)
                return false;

            Report(progress, "Downloading ProxyZapret " + manifest.version + "...", 28);
            var updateDirectory = Path.Combine(writableRoot, "runtime", "update");
            Directory.CreateDirectory(updateDirectory);
            var downloaded = Path.Combine(updateDirectory, "ProxyZapret.exe.download");
            using (var client = CreateUpdateClient())
            {
                client.Headers["User-Agent"] = "ProxyZapret-Updater/" + CurrentVersion;
                client.DownloadFile(manifest.url, downloaded);
            }

            Report(progress, "Verifying update package...", 68);
            var actualHash = ComputeSha256(downloaded);
            if (!String.Equals(actualHash, manifest.sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(downloaded);
                throw new InvalidOperationException("Downloaded update SHA-256 does not match the release manifest.");
            }

            Report(progress, "Preparing updater...", 82);
            UpdateUpdater(manifest, updaterPath, updateDirectory);
            Report(progress, "Restarting to apply update...", 96);
            Process.Start(new ProcessStartInfo
            {
                FileName = updaterPath,
                Arguments = String.Join(" ", new[] {
                    Process.GetCurrentProcess().Id.ToString(),
                    Quote(downloaded),
                    Quote(Application.ExecutablePath),
                    Quote("--no-update")
                }),
                WorkingDirectory = root,
                UseShellExecute = true
            });
            System.Threading.Thread.Sleep(600);
            return true;
        }

        public static void EnsureDataPayload()
        {
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (IsDataPayloadReady(root)) return;

            var writableRoot = GetWritableRoot();
            var settingsPath = Path.Combine(writableRoot, "config", "settings.local.json");
            if (!File.Exists(settingsPath))
                throw new InvalidOperationException("Update settings are missing; application data cannot be restored.");

            var json = new JavaScriptSerializer();
            var settings = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsPath, Encoding.UTF8));
            object rawManifestUrl;
            if (!settings.TryGetValue("updateManifestUrl", out rawManifestUrl) ||
                String.IsNullOrWhiteSpace(Convert.ToString(rawManifestUrl)))
                throw new InvalidOperationException("Update manifest URL is missing; application data cannot be restored.");

            UpdateManifest manifest;
            using (var client = CreateUpdateClient())
            {
                client.Headers["User-Agent"] = "ProxyZapret-Data/" + CurrentVersion;
                manifest = json.Deserialize<UpdateManifest>(
                    client.DownloadString(Convert.ToString(rawManifestUrl)));
            }
            ValidateManifest(manifest);
            if (String.IsNullOrWhiteSpace(manifest.dataUrl) ||
                String.IsNullOrWhiteSpace(manifest.dataSha256))
                throw new InvalidOperationException("Update manifest does not contain the application data package.");

            var updateDirectory = Path.Combine(writableRoot, "runtime", "data-update");
            if (Directory.Exists(updateDirectory)) Directory.Delete(updateDirectory, true);
            Directory.CreateDirectory(updateDirectory);
            var archive = Path.Combine(updateDirectory, "ProxyZapret-Data.zip");
            using (var client = CreateUpdateClient())
            {
                client.Headers["User-Agent"] = "ProxyZapret-Data/" + CurrentVersion;
                client.DownloadFile(manifest.dataUrl, archive);
            }
            if (!String.Equals(ComputeSha256(archive), manifest.dataSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Downloaded application data package failed SHA-256 verification.");

            var extracted = Path.Combine(updateDirectory, "extracted");
            ExtractArchiveSafely(archive, extracted);
            if (!IsDataPayloadReady(extracted))
                throw new InvalidOperationException("Downloaded application data package is incomplete.");
            InstallDataPayload(extracted, root);
            if (!IsDataPayloadReady(root))
                throw new InvalidOperationException("Application data package installation failed.");
        }

        public static void WriteUpdateLog(Exception exception)
        {
            try
            {
                var runtime = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "runtime");
                runtime = Path.Combine(GetWritableRoot(), "runtime");
                Directory.CreateDirectory(runtime);
                File.WriteAllText(Path.Combine(runtime, "update.error.log"), exception.ToString());
            }
            catch { }
        }

        private static void ValidateManifest(UpdateManifest manifest)
        {
            if (manifest == null || String.IsNullOrWhiteSpace(manifest.version) ||
                String.IsNullOrWhiteSpace(manifest.url) || String.IsNullOrWhiteSpace(manifest.sha256))
                throw new InvalidOperationException("Update manifest is incomplete.");
            if (manifest.sha256.Length != 64 || !manifest.sha256.All(Uri.IsHexDigit))
                throw new InvalidOperationException("Update manifest contains an invalid SHA-256 hash.");
            if (String.IsNullOrWhiteSpace(manifest.updaterUrl) != String.IsNullOrWhiteSpace(manifest.updaterSha256))
                throw new InvalidOperationException("Update manifest contains an incomplete updater package.");
            if (!String.IsNullOrWhiteSpace(manifest.updaterSha256) &&
                (manifest.updaterSha256.Length != 64 || !manifest.updaterSha256.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("Update manifest contains an invalid updater SHA-256 hash.");
            if (String.IsNullOrWhiteSpace(manifest.dataUrl) != String.IsNullOrWhiteSpace(manifest.dataSha256))
                throw new InvalidOperationException("Update manifest contains an incomplete data package.");
            if (!String.IsNullOrWhiteSpace(manifest.dataSha256) &&
                (manifest.dataSha256.Length != 64 || !manifest.dataSha256.All(Uri.IsHexDigit)))
                throw new InvalidOperationException("Update manifest contains an invalid data package SHA-256 hash.");
        }

        private static void Report(Action<string, int> progress, string text, int percent)
        {
            if (progress != null) progress(text, percent);
        }

        private static void UpdateUpdater(UpdateManifest manifest, string updaterPath, string updateDirectory)
        {
            if (String.IsNullOrWhiteSpace(manifest.updaterUrl) ||
                String.Equals(ComputeSha256(updaterPath), manifest.updaterSha256, StringComparison.OrdinalIgnoreCase))
                return;

            var downloaded = Path.Combine(updateDirectory, "ProxyZapret.Updater.exe.download");
            using (var client = CreateUpdateClient())
            {
                client.Headers["User-Agent"] = "ProxyZapret-Updater/" + CurrentVersion;
                client.DownloadFile(manifest.updaterUrl, downloaded);
            }
            if (!String.Equals(ComputeSha256(downloaded), manifest.updaterSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(downloaded);
                throw new InvalidOperationException("Downloaded updater SHA-256 does not match the release manifest.");
            }

            var backup = updaterPath + ".previous";
            if (File.Exists(backup)) File.Delete(backup);
            File.Copy(updaterPath, backup, true);
            try
            {
                File.Copy(downloaded, updaterPath, true);
                File.Delete(downloaded);
            }
            catch
            {
                File.Copy(backup, updaterPath, true);
                throw;
            }
        }

        private static int CompareVersions(string left, string right)
        {
            System.Version leftVersion;
            System.Version rightVersion;
            if (!System.Version.TryParse(left, out leftVersion) || !System.Version.TryParse(right, out rightVersion))
                throw new InvalidOperationException("Update manifest contains an invalid version.");
            return leftVersion.CompareTo(rightVersion);
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static bool IsDataPayloadReady(string root)
        {
#if PROXY_ONLY
            var rules = Path.Combine(root, "config", "routing-rules.json");
            return File.Exists(rules) && String.Equals(ComputeSha256(rules), BuildSecrets.RoutingRulesSha256, StringComparison.OrdinalIgnoreCase);
#else
            var zapret = Path.Combine(root, "core", "zapret2");
            foreach (var relative in new[] {
                Path.Combine("bin", "winws2.exe"),
                Path.Combine("bin", "WinDivert.dll"),
                Path.Combine("bin", "WinDivert64.sys"),
                Path.Combine("bin", "cygwin1.dll"),
                Path.Combine("bin", "cygiconv-2.dll"),
                Path.Combine("bin", "cygintl-8.dll"),
                Path.Combine("lua", "zapret-lib.lua"),
                Path.Combine("lua", "zapret-antidpi.lua"),
                Path.Combine("files", "quic_initial_www_google_com.bin"),
                Path.Combine("files", "tls_clienthello_www_google_com.bin"),
                Path.Combine("filters", "windivert_part.discord_media.txt"),
                Path.Combine("filters", "windivert_part.quic_initial_ietf.txt"),
                "version.txt"
            })
                if (!File.Exists(Path.Combine(zapret, relative))) return false;

            foreach (var name in new[] {
                "routing-rules.json", "zapret2-hostlist.txt",
                "zapret2-telegram-ipset.txt", "zapret2-whatsapp-ipset.txt",
                "zapret2-data-revision.txt"
            })
                if (!File.Exists(Path.Combine(root, "config", name))) return false;
            return String.Equals(
                File.ReadAllText(Path.Combine(root, "config", "zapret2-data-revision.txt"), Encoding.UTF8).Trim(),
                DataPayloadRevision,
                StringComparison.Ordinal
            );
#endif
        }

        private static void ExtractArchiveSafely(string archivePath, string destination)
        {
            Directory.CreateDirectory(destination);
            var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) +
                       Path.DirectorySeparatorChar;
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                foreach (var entry in archive.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Data package contains an unsafe path.");
                    if (String.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(target);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    entry.ExtractToFile(target, true);
                }
            }
        }

        private static void InstallDataPayload(string source, string destination)
        {
#if !PROXY_ONLY
            var sourceZapret = Path.Combine(source, "core", "zapret2");
            var destinationZapret = Path.Combine(destination, "core", "zapret2");
            var staged = destinationZapret + ".new";
            var backup = destinationZapret + ".previous";
            if (Directory.Exists(staged)) Directory.Delete(staged, true);
            CopyDirectory(sourceZapret, staged);
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(destinationZapret)) Directory.Move(destinationZapret, backup);
            try
            {
                Directory.Move(staged, destinationZapret);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
            }
            catch
            {
                if (!Directory.Exists(destinationZapret) && Directory.Exists(backup))
                    Directory.Move(backup, destinationZapret);
                throw;
            }
#endif

            var destinationConfig = Path.Combine(destination, "config");
            Directory.CreateDirectory(destinationConfig);
            foreach (var name in new[] {
                "routing-rules.json",
#if !PROXY_ONLY
                "zapret2-hostlist.txt",
                "zapret2-telegram-ipset.txt", "zapret2-whatsapp-ipset.txt",
                "zapret2-data-revision.txt"
#endif
            })
            {
                var target = Path.Combine(destinationConfig, name);
                var temporary = target + ".new";
                File.Copy(Path.Combine(source, "config", name), temporary, true);
                File.Copy(temporary, target, true);
                File.Delete(temporary);
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            foreach (var directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        private static WebClient CreateUpdateClient()
        {
            var client = new WebClient();
            client.Proxy = null;
            return client;
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string GetWritableRoot()
        {
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            if (File.Exists(Path.Combine(root, "config", "settings.local.json")))
                return root;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ProxyZapret"
            );
        }
    }

    internal sealed class UpdateForm : Form
    {
        private readonly Label detail;
        private readonly CrispProgressBar progressBar;
        private readonly Color background = Color.FromArgb(14, 18, 27);
        private readonly Color card = Color.FromArgb(24, 31, 45);
        private readonly Color muted = Color.FromArgb(145, 157, 178);
        private readonly Color accent = Color.FromArgb(67, 211, 164);

        public UpdateForm()
        {
            Text = "ProxyZapret Update";
            ClientSize = new Size(420, 230);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None;
            BackColor = background;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9F);
            Padding = new Padding(1);

            var title = new Label
            {
                Text = "Updating ProxyZapret",
                Font = new Font("Segoe UI Semibold", 18F, FontStyle.Bold),
                ForeColor = Color.White,
                AutoSize = true,
                BackColor = background,
                Location = new Point(34, 34)
            };
            Controls.Add(title);

            var version = new Label
            {
                Text = "current v" + UpdateManager.Version,
                Font = new Font("Segoe UI", 9F),
                ForeColor = accent,
                AutoSize = true,
                BackColor = background,
                Location = new Point(36, 73)
            };
            Controls.Add(version);

            var panel = new UpdatePanel
            {
                Location = new Point(34, 112),
                Size = new Size(352, 82),
                BackColor = background
            };
            Controls.Add(panel);

            detail = new Label
            {
                Text = "Checking for updates...",
                Font = new Font("Segoe UI", 9.5F),
                ForeColor = Color.FromArgb(225, 231, 240),
                AutoSize = false,
                Size = new Size(308, 22),
                Location = new Point(22, 17),
                BackColor = Color.Transparent
            };
            panel.Controls.Add(detail);

            progressBar = new CrispProgressBar
            {
                Value = 5,
                Size = new Size(308, 18),
                Location = new Point(22, 48)
            };
            panel.Controls.Add(progressBar);
        }

        public void SetProgress(string text, int percent)
        {
            detail.Text = text;
            progressBar.Value = percent;
            Refresh();
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            eventArgs.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(50, 60, 78)))
                eventArgs.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

#if !PROXY_ONLY
    internal sealed class ModeSelector : Control
    {
        private ConnectionMode selectedMode;
        public event EventHandler SelectedModeChanged;

        public ModeSelector()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI Semibold", 9.5F, FontStyle.Bold);
        }

        public ConnectionMode SelectedMode
        {
            get { return selectedMode; }
            set
            {
                if (selectedMode == value) return;
                selectedMode = value;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs eventArgs)
        {
            base.OnMouseUp(eventArgs);
            if (!Enabled || eventArgs.Button != MouseButtons.Left) return;
            var mode = eventArgs.X < Width / 2 ? ConnectionMode.Proxy : ConnectionMode.Zapret2;
            if (mode == selectedMode) return;
            selectedMode = mode;
            Invalidate();
            if (SelectedModeChanged != null) SelectedModeChanged(this, EventArgs.Empty);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var backgroundPath = UiDrawing.RoundedRectangle(bounds, 12))
            using (var backgroundBrush = new SolidBrush(Color.FromArgb(24, 31, 45)))
                graphics.FillPath(backgroundBrush, backgroundPath);

            var selected = selectedMode == ConnectionMode.Proxy
                ? new Rectangle(4, 4, Width / 2 - 6, Height - 8)
                : new Rectangle(Width / 2 + 2, 4, Width / 2 - 6, Height - 8);
            using (var selectedPath = UiDrawing.RoundedRectangle(selected, 9))
            using (var selectedBrush = new SolidBrush(Enabled ? Color.FromArgb(67, 211, 164) : Color.FromArgb(55, 88, 86)))
                graphics.FillPath(selectedBrush, selectedPath);

            DrawLabel(graphics, "PROXY", new Rectangle(0, 0, Width / 2, Height), selectedMode == ConnectionMode.Proxy);
            DrawLabel(graphics, "ZAPRET 2", new Rectangle(Width / 2, 0, Width - Width / 2, Height), selectedMode == ConnectionMode.Zapret2);
        }

        private void DrawLabel(Graphics graphics, string text, Rectangle bounds, bool selected)
        {
            var color = selected ? Color.FromArgb(14, 18, 27) : Color.FromArgb(176, 187, 205);
            if (!Enabled && !selected) color = Color.FromArgb(105, 116, 134);
            TextRenderer.DrawText(graphics, text, Font, bounds, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

#endif
    internal sealed class MainForm : Form
    {
        private readonly ClientController controller;
        private readonly Label status;
        private readonly Label statusDetail;
        private readonly RoundButton toggle;
        private readonly NotifyIcon tray;
        private readonly Timer refreshTimer;
        private readonly Timer processStateTimer;
        private readonly StatusPanel statusPanel;
#if !PROXY_ONLY
        private readonly ModeSelector modeSelector;
#endif
        private readonly Label footer;
        private readonly Color background = Color.FromArgb(14, 18, 27);
        private readonly Color card = Color.FromArgb(24, 31, 45);
        private readonly Color muted = Color.FromArgb(145, 157, 178);
        private readonly Color accent = Color.FromArgb(67, 211, 164);
        private readonly Icon brandIcon;
        private readonly Icon taskbarIcon;
        private readonly Icon trayIcon;
        private bool connectionBusy;
        private bool exitRequested;

        public MainForm(ClientController controller)
        {
            this.controller = controller;
            this.controller.RunningStateChanged += ControllerRunningStateChanged;
            brandIcon = BrandIconRenderer.CreateIcon(32);
            taskbarIcon = BrandIconRenderer.CreateIcon(48);
            trayIcon = BrandIconRenderer.CreateIcon(16);
            Text = "ProxyZapret";
            ClientSize = new Size(440, 590);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            BackColor = background;
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 9F);
            Icon = brandIcon;
            Padding = new Padding(1);

            var titleBar = new Panel
            {
                Location = new Point(1, 1),
                Size = new Size(438, 38),
                BackColor = Color.FromArgb(21, 26, 37)
            };
            titleBar.MouseDown += DragWindow;
            Controls.Add(titleBar);

            var windowIcon = new PictureBox
            {
                Image = BrandIconRenderer.CreateBitmap(18),
                SizeMode = PictureBoxSizeMode.Normal,
                Location = new Point(10, 9),
                Size = new Size(18, 18),
                BackColor = titleBar.BackColor
            };
            windowIcon.MouseDown += DragWindow;
            titleBar.Controls.Add(windowIcon);

            var windowTitle = new Label
            {
                Text = "ProxyZapret " + UpdateManager.Version,
                Font = new Font("Segoe UI", 9F),
                ForeColor = Color.FromArgb(209, 217, 230),
                AutoSize = true,
                BackColor = titleBar.BackColor,
                Location = new Point(36, 10)
            };
            windowTitle.MouseDown += DragWindow;
            titleBar.Controls.Add(windowTitle);

            var minimize = CreateCaptionButton("_", 360, titleBar.BackColor, Color.FromArgb(225, 231, 240));
            minimize.Text = "_";
            minimize.Location = new Point(360, 1);
            minimize.Click += delegate { WindowState = FormWindowState.Minimized; };
            titleBar.Controls.Add(minimize);

            var close = CreateCaptionButton("X", 398, titleBar.BackColor, Color.FromArgb(225, 231, 240));
            close.Text = "X";
            close.Location = new Point(398, 1);
            close.FlatAppearance.MouseOverBackColor = Color.FromArgb(192, 64, 72);
            close.Click += delegate { Hide(); };
            titleBar.Controls.Add(close);

            var brand = new BrandPanel
            {
                Location = new Point(34, 64),
                Size = new Size(372, 66),
                BackColor = background
            };
            Controls.Add(brand);

            var title = new Label
            {
                Text = "ProxyZapret",
                Font = new Font("Segoe UI Semibold", 20, FontStyle.Bold),
                ForeColor = Color.White,
                AutoSize = true,
                BackColor = background,
                Location = new Point(104, 68)
            };
            Controls.Add(title);

            var version = new Label
            {
                Text = "v" + UpdateManager.Version,
                Font = new Font("Segoe UI", 9F),
                ForeColor = Color.FromArgb(67, 211, 164),
                AutoSize = true,
                BackColor = background,
                Location = new Point(300, 80)
            };
            Controls.Add(version);

            var subtitle = new Label
            {
                Text = "Selective access for Windows",
                Font = new Font("Segoe UI", 9F),
                ForeColor = muted,
                AutoSize = true,
                BackColor = background,
                Location = new Point(106, 104)
            };
            Controls.Add(subtitle);

#if !PROXY_ONLY
            modeSelector = new ModeSelector
            {
                Location = new Point(34, 142),
                Size = new Size(372, 46),
                BackColor = background,
                SelectedMode = controller.SelectedMode
            };
            modeSelector.SelectedModeChanged += delegate
            {
                try { controller.SelectMode(modeSelector.SelectedMode); }
                catch (Exception exception) { MessageBox.Show(exception.Message, "ProxyZapret", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                UpdateUi();
            };
            Controls.Add(modeSelector);
#endif

            statusPanel = new StatusPanel
            {
                Location = new Point(34, 208),
                Size = new Size(372, 190),
                BackColor = background
            };
            Controls.Add(statusPanel);

            status = new Label
            {
                Text = "Protection is off",
                Font = new Font("Segoe UI Semibold", 16, FontStyle.Bold),
                ForeColor = Color.White,
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(320, 32),
                BackColor = Color.Transparent,
                Location = new Point(26, 124)
            };
            statusPanel.Controls.Add(status);

            statusDetail = new Label
            {
                Text = "Blocked resources will open directly",
                Font = new Font("Segoe UI", 9F),
                ForeColor = muted,
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(320, 24),
                BackColor = Color.Transparent,
                Location = new Point(26, 154)
            };
            statusPanel.Controls.Add(statusDetail);

            toggle = new RoundButton
            {
                Text = "TURN ON",
                Font = new Font("Segoe UI Semibold", 11F, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                ForeColor = background,
                BackColor = accent,
                Cursor = Cursors.Hand,
                Size = new Size(252, 54),
                Location = new Point(94, 428),
                Radius = 14
            };
            toggle.FlatAppearance.BorderSize = 0;
            toggle.Click += ToggleClick;
            Controls.Add(toggle);

            footer = new Label
            {
                Text = "Version " + UpdateManager.Version,
                Font = new Font("Segoe UI", 8.5F),
                ForeColor = muted,
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(390, 28),
                Location = new Point(25, 520),
                BackColor = background
            };
            Controls.Add(footer);
#if PROXY_ONLY
            ClientSize = new Size(440, 524);
            statusPanel.Top -= 66;
            toggle.Top -= 66;
            footer.Top -= 66;
#endif

            var menu = new ContextMenuStrip();
            menu.Items.Add("Open", null, delegate { ShowWindow(); });
            menu.Items.Add("Exit", null, delegate { ExitApplication(); });

            tray = new NotifyIcon
            {
                Icon = trayIcon,
                Text = "ProxyZapret",
                Visible = true,
                ContextMenuStrip = menu
            };
            tray.DoubleClick += delegate { ShowWindow(); };

            FormClosing += delegate(object sender, FormClosingEventArgs eventArgs)
            {
                if (eventArgs.CloseReason == CloseReason.UserClosing)
                {
                    eventArgs.Cancel = true;
                    Hide();
                }
            };

            refreshTimer = new Timer { Interval = 60000 };
            refreshTimer.Tick += async delegate
            {
                if (connectionBusy || !controller.IsRunning) return;
                connectionBusy = true;
                toggle.Enabled = false;
                try { await System.Threading.Tasks.Task.Run(() => controller.RefreshIfDue()); }
                catch { PrivateDiagnostics.Emit("core-warning", "Subscription refresh or proxy verification failed."); }
                finally
                {
                    connectionBusy = false;
                    toggle.Enabled = true;
                    UpdateUi();
                    if (exitRequested) ExitApplication();
                }
            };
            refreshTimer.Start();

            processStateTimer = new Timer { Interval = 1000 };
            processStateTimer.Tick += delegate { UpdateUi(); };
            processStateTimer.Start();
            Shown += delegate { controller.PrepareCoreUpdate(); };
            UpdateUi();
        }

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr windowHandle, int message, int parameter, int value);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr windowHandle, int message, IntPtr parameter, IntPtr value);

        protected override void OnHandleCreated(EventArgs eventArgs)
        {
            base.OnHandleCreated(eventArgs);
            ApplyWindowIcons();
        }

        private void ApplyWindowIcons()
        {
            const int wmSetIcon = 0x80;
            SendMessage(Handle, wmSetIcon, new IntPtr(0), trayIcon.Handle);
            SendMessage(Handle, wmSetIcon, new IntPtr(1), taskbarIcon.Handle);
        }

        private Button CreateCaptionButton(string text, int x, Color baseColor, Color textColor)
        {
            var button = new Button
            {
                Text = text,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 12F),
                ForeColor = textColor,
                BackColor = baseColor,
                TabStop = false,
                Size = new Size(36, 34),
                Location = new Point(x, 1),
                Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.MouseOverBackColor = Color.FromArgb(48, 56, 72);
            button.FlatAppearance.MouseDownBackColor = Color.FromArgb(58, 68, 86);
            return button;
        }

        private void DragWindow(object sender, MouseEventArgs eventArgs)
        {
            if (eventArgs.Button != MouseButtons.Left) return;
            ReleaseCapture();
            SendMessage(Handle, 0xA1, 0x2, 0);
        }

        private async void ToggleClick(object sender, EventArgs eventArgs)
        {
            if (connectionBusy) return;
            connectionBusy = true;
            var wasRunning = controller.IsRunning;
            try
            {
                toggle.Enabled = false;
#if !PROXY_ONLY
                modeSelector.Enabled = false;
#endif
                status.Text = controller.IsRunning ? "Disconnecting..." : "Connecting...";
                await System.Threading.Tasks.Task.Run(delegate
                {
                    if (wasRunning) controller.Stop();
                    else controller.Start();
                });
                if (!wasRunning && controller.IsRunning)
                {
                    UpdateUi();
                    Hide();
#if PROXY_ONLY
                    tray.ShowBalloonTip(1500, "ProxyZapret", "Connected. The app is running in the tray.", ToolTipIcon.Info);
#else
                    tray.ShowBalloonTip(1500, "ProxyZapret", controller.ActiveMode == ConnectionMode.Zapret2
                        ? "Zapret 2 engine started. Service access is not verified."
                        : "Connected. The app is running in the tray.", ToolTipIcon.Info);
#endif
                }
            }
            catch (Exception exception)
            {
                MessageBox.Show(exception.Message, "ProxyZapret", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                connectionBusy = false;
                toggle.Enabled = true;
                UpdateUi();
                if (exitRequested) ExitApplication();
            }
        }

        private void UpdateUi()
        {
            if (connectionBusy) return;
            if (controller.IsRunning)
            {
#if PROXY_ONLY
                status.Text = "Protection is active";
                statusDetail.Text = "Restricted services use the secure proxy route";
#else
                status.Text = controller.ActiveMode == ConnectionMode.Zapret2 ? "Zapret 2 is running" : "Protection is active";
                statusDetail.Text = controller.ActiveMode == ConnectionMode.Zapret2
                    ? "Engine started; service access is not verified"
                    : "Restricted services use the secure proxy route";
#endif
                status.ForeColor = Color.White;
                toggle.Text = "TURN OFF";
                toggle.BackColor = Color.FromArgb(34, 44, 62);
                toggle.ForeColor = Color.FromArgb(225, 231, 240);
#if PROXY_ONLY
                tray.Text = "ProxyZapret: Proxy active";
#else
                tray.Text = "ProxyZapret: " + (controller.ActiveMode == ConnectionMode.Zapret2 ? "Zapret 2" : "Proxy") + " active";
#endif
                statusPanel.Active = true;
            }
            else
            {
                status.Text = "Protection is off";
#if PROXY_ONLY
                statusDetail.Text = "Ready to connect";
#else
                statusDetail.Text = "Selected mode: " + (controller.SelectedMode == ConnectionMode.Zapret2 ? "Zapret 2" : "Proxy");
#endif
                status.ForeColor = Color.White;
                toggle.Text = "TURN ON";
                toggle.BackColor = accent;
                toggle.ForeColor = background;
                tray.Text = "ProxyZapret: off";
                statusPanel.Active = false;
            }
#if !PROXY_ONLY
            modeSelector.SelectedMode = controller.SelectedMode;
            modeSelector.Enabled = !controller.IsRunning;
            footer.Text = controller.SelectedMode == ConnectionMode.Zapret2
                ? "Version " + UpdateManager.Version + " - Zapret 2 leaves system DNS unchanged"
                : "Version " + UpdateManager.Version + " - only restricted services are proxied";
            modeSelector.Invalidate();
#else
            footer.Text = "Version " + UpdateManager.Version + " - only restricted services are proxied";
#endif
            statusPanel.Invalidate();
        }

        private void ControllerRunningStateChanged(object sender, EventArgs eventArgs)
        {
            if (IsDisposed || Disposing) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (!IsDisposed && !Disposing) UpdateUi();
                });
            }
            catch (InvalidOperationException) { }
        }

        private void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void ExitApplication()
        {
            if (connectionBusy) { exitRequested = true; return; }
            controller.Stop();
            PrivateDiagnostics.Emit("app", "ProxyZapret app stopped");
            tray.Visible = false;
            Application.Exit();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                controller.RunningStateChanged -= ControllerRunningStateChanged;
                if (refreshTimer != null) refreshTimer.Dispose();
                if (processStateTimer != null) processStateTimer.Dispose();
                if (tray != null) tray.Dispose();
                if (brandIcon != null) brandIcon.Dispose();
                if (taskbarIcon != null) taskbarIcon.Dispose();
                if (trayIcon != null) trayIcon.Dispose();
            }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            eventArgs.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(Color.FromArgb(50, 60, 78)))
                eventArgs.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    internal sealed class UpdatePanel : Panel
    {
        public UpdatePanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.None;
            using (var brush = new SolidBrush(Color.FromArgb(24, 31, 45)))
                graphics.FillRectangle(brush, 0, 0, Width, Height);
            using (var pen = new Pen(Color.FromArgb(36, 46, 64)))
                graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    internal sealed class CrispProgressBar : Control
    {
        private int value;

        public int Value
        {
            get { return value; }
            set
            {
                this.value = Math.Max(0, Math.Min(100, value));
                Invalidate();
            }
        }

        public CrispProgressBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            value = 0;
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.None;
            using (var background = new SolidBrush(Color.FromArgb(36, 46, 64)))
                graphics.FillRectangle(background, 0, 0, Width, Height);
            var fillWidth = Math.Max(2, (Width * value) / 100);
            using (var fill = new SolidBrush(Color.FromArgb(67, 211, 164)))
                graphics.FillRectangle(fill, 0, 0, fillWidth, Height);
            using (var pen = new Pen(Color.FromArgb(55, 68, 90)))
                graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }

    internal static class BrandIconRenderer
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public static Icon CreateIcon(int size)
        {
            using (var bitmap = CreateBitmap(size))
            {
                var handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle))
                        return (Icon)icon.Clone();
                }
                finally
                {
                    DestroyIcon(handle);
                }
            }
        }

        public static Bitmap CreateBitmap(int size)
        {
            var bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.Clear(Color.Transparent);
                Draw(graphics, new RectangleF(0, 0, size, size), size >= 24, true);
            }
            return bitmap;
        }

        public static void SaveMultiSizeIcon(string path)
        {
            var sizes = new[] { 16, 24, 32, 48, 64, 128, 256 };
            var images = new List<byte[]>();
            foreach (var size in sizes)
            {
                using (var bitmap = CreateBitmap(size))
                using (var stream = new MemoryStream())
                {
                    bitmap.Save(stream, ImageFormat.Png);
                    images.Add(stream.ToArray());
                }
            }

            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)images.Count);

                var offset = 6 + (16 * images.Count);
                for (var index = 0; index < images.Count; index++)
                {
                    var size = sizes[index];
                    var data = images[index];
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)0);
                    writer.Write((byte)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write((uint)data.Length);
                    writer.Write((uint)offset);
                    offset += data.Length;
                }

                foreach (var data in images)
                    writer.Write(data);
            }
        }

        public static void Draw(Graphics graphics, RectangleF bounds, bool drawCheck)
        {
            Draw(graphics, bounds, drawCheck, true);
        }

        public static void Draw(Graphics graphics, RectangleF bounds, bool drawCheck, bool active)
        {
            var scale = Math.Min(bounds.Width, bounds.Height) / 256F;
            var offsetX = bounds.X + (bounds.Width - (256F * scale)) / 2F;
            var offsetY = bounds.Y + (bounds.Height - (256F * scale)) / 2F;
            var topColor = active ? Color.FromArgb(255, 77, 211, 168) : Color.FromArgb(255, 108, 122, 146);
            var bottomColor = active ? Color.FromArgb(255, 55, 126, 255) : Color.FromArgb(255, 65, 78, 104);
            var ringColor = active ? Color.FromArgb(130, 91, 166, 255) : Color.FromArgb(105, 94, 111, 140);
            var borderColor = active ? Color.FromArgb(235, 238, 246, 255) : Color.FromArgb(210, 163, 174, 196);

            using (var backgroundPath = UiDrawing.RoundedRectangleF(
                new RectangleF(offsetX + 18F * scale, offsetY + 18F * scale, 220F * scale, 220F * scale),
                48F * scale
            ))
            using (var background = new LinearGradientBrush(
                new RectangleF(offsetX + 18F * scale, offsetY + 18F * scale, 220F * scale, 220F * scale),
                Color.FromArgb(255, 18, 25, 38),
                Color.FromArgb(255, 8, 13, 24),
                LinearGradientMode.ForwardDiagonal
            ))
            using (var ring = new Pen(ringColor, Math.Max(1F, 7F * scale)))
            {
                ring.LineJoin = LineJoin.Round;
                graphics.FillPath(background, backgroundPath);
                graphics.DrawPath(ring, backgroundPath);
            }

            var shieldPoints = new[] {
                new PointF(offsetX + 128F * scale, offsetY + 55F * scale),
                new PointF(offsetX + 184F * scale, offsetY + 77F * scale),
                new PointF(offsetX + 174F * scale, offsetY + 158F * scale),
                new PointF(offsetX + 128F * scale, offsetY + 205F * scale),
                new PointF(offsetX + 82F * scale, offsetY + 158F * scale),
                new PointF(offsetX + 72F * scale, offsetY + 77F * scale)
            };

            using (var shield = new GraphicsPath())
            {
                shield.AddPolygon(shieldPoints);
                using (var fill = new LinearGradientBrush(
                    new RectangleF(offsetX + 70F * scale, offsetY + 50F * scale, 116F * scale, 160F * scale),
                    topColor,
                    bottomColor,
                    LinearGradientMode.ForwardDiagonal
                ))
                using (var border = new Pen(borderColor, Math.Max(1.4F, 9F * scale)))
                {
                    border.LineJoin = LineJoin.Round;
                    graphics.FillPath(fill, shield);
                    graphics.DrawPath(border, shield);
                }
            }

            if (!drawCheck) return;

            using (var check = new Pen(active ? Color.FromArgb(255, 245, 250, 255) : Color.FromArgb(255, 205, 214, 232), Math.Max(1.8F, 13F * scale)))
            {
                check.StartCap = LineCap.Round;
                check.EndCap = LineCap.Round;
                check.LineJoin = LineJoin.Round;
                if (active)
                {
                    graphics.DrawLines(check, new[] {
                        new PointF(offsetX + 101F * scale, offsetY + 133F * scale),
                        new PointF(offsetX + 121F * scale, offsetY + 153F * scale),
                        new PointF(offsetX + 158F * scale, offsetY + 109F * scale)
                    });
                }
                else
                {
                    graphics.DrawLine(check, offsetX + 101F * scale, offsetY + 128F * scale, offsetX + 155F * scale, offsetY + 128F * scale);
                }
            }
        }
    }

    internal sealed class BrandPanel : Panel
    {
        public BrandPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            BrandIconRenderer.Draw(graphics, new RectangleF(0, 5, 56, 56), true);
        }
    }

    internal sealed class RoundButton : Button
    {
        public int Radius { get; set; }

        public RoundButton()
        {
            Radius = 12;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiDrawing.RoundedRectangle(bounds, Radius))
            using (var brush = new SolidBrush(BackColor))
                graphics.FillPath(brush, path);
            TextRenderer.DrawText(
                graphics,
                Text,
                Font,
                bounds,
                Enabled ? ForeColor : Color.FromArgb(130, 140, 155),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
            );
        }
    }

    internal sealed class StatusPanel : Panel
    {
        public bool Active { get; set; }

        public StatusPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            var graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiDrawing.RoundedRectangle(bounds, 18))
            using (var brush = new LinearGradientBrush(
                bounds,
                Active ? Color.FromArgb(27, 42, 58) : Color.FromArgb(24, 31, 45),
                Active ? Color.FromArgb(20, 31, 48) : Color.FromArgb(19, 25, 37),
                LinearGradientMode.ForwardDiagonal
            ))
            using (var border = new Pen(Active ? Color.FromArgb(64, 157, 209, 182) : Color.FromArgb(42, 53, 72)))
            {
                graphics.FillPath(brush, path);
                graphics.DrawPath(border, path);
            }

            var centerX = Width / 2;
            var centerY = 58;
            BrandIconRenderer.Draw(graphics, new RectangleF(centerX - 42, centerY - 42, 84, 84), true, Active);

            var badgeText = Active ? "SECURE ROUTE" : "STANDBY";
            var badgeColor = Active ? Color.FromArgb(67, 211, 164) : Color.FromArgb(128, 142, 166);
            var badgeBounds = new Rectangle(centerX - 56, centerY + 39, 112, 24);
            using (var badgePath = UiDrawing.RoundedRectangle(badgeBounds, 12))
            using (var badgeBrush = new SolidBrush(Active ? Color.FromArgb(31, 72, 62) : Color.FromArgb(37, 47, 65)))
            using (var badgePen = new Pen(Active ? Color.FromArgb(68, 99, 213, 176) : Color.FromArgb(55, 68, 90)))
            {
                graphics.FillPath(badgeBrush, badgePath);
                graphics.DrawPath(badgePen, badgePath);
            }
            using (var badgeFont = new Font("Segoe UI Semibold", 7.5F, FontStyle.Bold))
            {
                TextRenderer.DrawText(
                    graphics,
                    badgeText,
                    badgeFont,
                    badgeBounds,
                    badgeColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                );
            }
        }
    }

    internal static class UiDrawing
    {
        public static GraphicsPath RoundedRectangle(Rectangle bounds, int radius)
        {
            var diameter = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static GraphicsPath RoundedRectangleF(RectangleF bounds, float radius)
        {
            var diameter = radius * 2F;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal enum ConnectionMode
    {
        Proxy,
#if !PROXY_ONLY
        Zapret2
#endif
    }

#if !PROXY_ONLY
    internal sealed class ZapretInstallation
    {
        public string Root { get; set; }
        public string Version { get; set; }
    }

#endif
    internal static class CoreProcessLifetime
    {
        private static readonly Microsoft.Win32.SafeHandles.SafeFileHandle job = CreateJob();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int informationClass, IntPtr information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(Microsoft.Win32.SafeHandles.SafeFileHandle handle, IntPtr process);

        private static Microsoft.Win32.SafeHandles.SafeFileHandle CreateJob()
        {
            var handle = CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, for the application's x64 build.
            var buffer = Marshal.AllocHGlobal(144);
            try
            {
                Marshal.Copy(new byte[144], 0, buffer, 144);
                Marshal.WriteInt32(buffer, 16, 0x2000); // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                if (!SetInformationJobObject(handle, 9, buffer, 144))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return handle;
            }
            catch { handle.Dispose(); throw; }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        public static void Attach(Process process)
        {
            if (!AssignProcessToJobObject(job, process.Handle))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
    }

#if !PROXY_ONLY
    internal static class ZapretDriverManager
    {
        public static void StopOwnedProcess(Process process)
        {
            if (process == null) return;
            // Closing this process releases its WinDivert handles. The driver is shared.
            if (process.HasExited) return;
            try { process.Kill(); }
            catch (InvalidOperationException) { if (!process.HasExited) throw; }
            if (!process.WaitForExit(5000))
                throw new TimeoutException("The owned Zapret 2 process did not stop.");
        }
    }

    internal static class ZapretComponentManager
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/bol-van/zapret2/releases/latest";
        private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
        private static readonly string[] BinaryFiles = {
            "winws2.exe", "WinDivert.dll", "WinDivert64.sys", "cygwin1.dll"
        };
        private static readonly string[] RequiredFiles = {
            "version.txt",
            "bin\\winws2.exe",
            "bin\\WinDivert.dll",
            "bin\\WinDivert64.sys",
            "bin\\cygwin1.dll",
            "bin\\cygiconv-2.dll",
            "bin\\cygintl-8.dll",
            "lua\\zapret-lib.lua",
            "lua\\zapret-antidpi.lua",
            "files\\quic_initial_www_google_com.bin",
            "files\\tls_clienthello_www_google_com.bin",
            "filters\\windivert_part.discord_media.txt",
            "filters\\windivert_part.quic_initial_ietf.txt"
        };

        public static ZapretInstallation EnsureReady(string applicationRoot, string writableRoot, string runtime)
        {
            var bundled = Path.Combine(applicationRoot, "core", "zapret2");
            if (!IsReady(bundled))
                throw new InvalidOperationException("Bundled Zapret 2 components are incomplete.");

            var versionsRoot = Path.Combine(writableRoot, "zapret2", "versions");
            Directory.CreateDirectory(versionsRoot);
            var bundledTarget = Path.Combine(versionsRoot, ReadVersion(bundled));
            if (!PackageMatches(bundled, bundledTarget)) ReplaceDirectory(bundled, bundledTarget);
            var active = GetNewestReadyVersion(versionsRoot) ?? bundledTarget;

            try
            {
                if (IsUpdateCheckDue(runtime))
                {
                    MarkUpdateCheck(runtime);
                    active = TryInstallLatest(versionsRoot, active, runtime);
                }
            }
            catch (Exception exception)
            {
                PrivateDiagnostics.Emit("core-warning", "Zapret 2 update check failed: " + exception.Message);
                if (!IsReady(active)) throw;
            }

            return new ZapretInstallation { Root = active, Version = ReadVersion(active) };
        }

        private static string GetNewestReadyVersion(string versionsRoot)
        {
            string newest = null;
            foreach (var path in Directory.GetDirectories(versionsRoot))
            {
                if (!IsReady(path)) continue;
                if (newest == null || CompareVersions(ReadVersion(path), ReadVersion(newest)) > 0)
                    newest = path;
            }
            return newest;
        }

        private static bool IsReady(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) return false;
            return RequiredFiles.All(relative => File.Exists(Path.Combine(root, relative)));
        }

        private static bool PackageMatches(string source, string destination)
        {
            if (!IsReady(source) || !IsReady(destination)) return false;
            foreach (var relative in RequiredFiles)
            {
                var sourcePath = Path.Combine(source, relative);
                var destinationPath = Path.Combine(destination, relative);
                var sourceInfo = new FileInfo(sourcePath);
                var destinationInfo = new FileInfo(destinationPath);
                if (sourceInfo.Length != destinationInfo.Length ||
                    !String.Equals(ComputeSha256(sourcePath), ComputeSha256(destinationPath), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        private static string ReadVersion(string root)
        {
            return File.ReadAllText(Path.Combine(root, "version.txt"), Encoding.UTF8).Trim().TrimStart('v');
        }

        private static int CompareVersions(string left, string right)
        {
            Version leftVersion;
            Version rightVersion;
            if (!Version.TryParse(left, out leftVersion) || !Version.TryParse(right, out rightVersion)) return 0;
            return leftVersion.CompareTo(rightVersion);
        }

        private static bool IsUpdateCheckDue(string runtime)
        {
            var path = Path.Combine(runtime, "zapret2-update-check.txt");
            DateTime last;
            return !File.Exists(path) ||
                   !DateTime.TryParse(File.ReadAllText(path, Encoding.UTF8), out last) ||
                   DateTime.UtcNow - last.ToUniversalTime() >= CheckInterval;
        }

        private static void MarkUpdateCheck(string runtime)
        {
            Directory.CreateDirectory(runtime);
            File.WriteAllText(
                Path.Combine(runtime, "zapret2-update-check.txt"),
                DateTime.UtcNow.ToString("o"),
                new UTF8Encoding(false)
            );
        }

        private static string TryInstallLatest(string versionsRoot, string active, string runtime)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> release;
            using (var client = CreateClient())
                release = json.Deserialize<Dictionary<string, object>>(client.DownloadString(LatestReleaseApi));

            var tag = Convert.ToString(release["tag_name"]);
            var version = tag.TrimStart('v');
            if (CompareVersions(version, ReadVersion(active)) <= 0) return active;
            var destination = Path.Combine(versionsRoot, version);
            if (IsReady(destination)) return destination;

            string archiveUrl = null;
            string checksumUrl = null;
            foreach (var value in (IEnumerable)release["assets"])
            {
                var asset = (Dictionary<string, object>)value;
                var name = Convert.ToString(asset["name"]);
                if (String.Equals(name, "zapret2-" + tag + ".zip", StringComparison.OrdinalIgnoreCase))
                    archiveUrl = Convert.ToString(asset["browser_download_url"]);
                else if (String.Equals(name, "sha256sum.txt", StringComparison.OrdinalIgnoreCase))
                    checksumUrl = Convert.ToString(asset["browser_download_url"]);
            }
            if (String.IsNullOrWhiteSpace(archiveUrl) || String.IsNullOrWhiteSpace(checksumUrl))
                throw new InvalidOperationException("Official Zapret 2 release assets are incomplete.");

            var updateRoot = Path.Combine(runtime, "zapret2-update");
            if (Directory.Exists(updateRoot)) Directory.Delete(updateRoot, true);
            Directory.CreateDirectory(updateRoot);
            var archive = Path.Combine(updateRoot, "zapret2.zip");
            var checksums = Path.Combine(updateRoot, "sha256sum.txt");
            using (var client = CreateClient())
            {
                client.DownloadFile(archiveUrl, archive);
                client.DownloadFile(checksumUrl, checksums);
            }

            var extracted = Path.Combine(updateRoot, "extracted");
            ZipFile.ExtractToDirectory(archive, extracted);
            var source = Directory.GetDirectories(extracted)
                .FirstOrDefault(path => Directory.Exists(Path.Combine(path, "binaries", "windows-x86_64")));
            if (source == null) throw new InvalidOperationException("Zapret 2 archive layout is unsupported.");
            ValidateBinaries(source, checksums, tag);

            var staged = Path.Combine(updateRoot, "staged");
            CreatePackage(source, staged, version, active);
            ReplaceDirectory(staged, destination);
            PrivateDiagnostics.Emit("subscription", "Zapret 2 components updated to " + version);
            return destination;
        }

        private static void ValidateBinaries(string source, string checksumPath, string tag)
        {
            var lines = File.ReadAllLines(checksumPath, Encoding.UTF8);
            foreach (var name in BinaryFiles)
            {
                var relative = "zapret2-" + tag + "/binaries/windows-x86_64/" + name;
                var line = lines.FirstOrDefault(value => value.EndsWith("  " + relative, StringComparison.Ordinal));
                if (line == null) throw new InvalidOperationException("Missing official checksum for " + name + ".");
                var expected = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
                var actual = ComputeSha256(Path.Combine(source, "binaries", "windows-x86_64", name));
                if (!String.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Zapret 2 checksum mismatch for " + name + ".");
            }
        }

        private static void CreatePackage(string source, string destination, string version, string active)
        {
            Directory.CreateDirectory(Path.Combine(destination, "bin"));
            Directory.CreateDirectory(Path.Combine(destination, "lua"));
            Directory.CreateDirectory(Path.Combine(destination, "files"));
            Directory.CreateDirectory(Path.Combine(destination, "filters"));
            foreach (var name in BinaryFiles)
                File.Copy(Path.Combine(source, "binaries", "windows-x86_64", name), Path.Combine(destination, "bin", name), true);
            foreach (var name in new[] { "cygiconv-2.dll", "cygintl-8.dll" })
                File.Copy(Path.Combine(active, "bin", name), Path.Combine(destination, "bin", name), true);
            File.Copy(Path.Combine(source, "lua", "zapret-lib.lua"), Path.Combine(destination, "lua", "zapret-lib.lua"), true);
            File.Copy(Path.Combine(source, "lua", "zapret-antidpi.lua"), Path.Combine(destination, "lua", "zapret-antidpi.lua"), true);
            File.Copy(Path.Combine(source, "files", "fake", "quic_initial_www_google_com.bin"), Path.Combine(destination, "files", "quic_initial_www_google_com.bin"), true);
            File.Copy(Path.Combine(source, "files", "fake", "tls_clienthello_www_google_com.bin"), Path.Combine(destination, "files", "tls_clienthello_www_google_com.bin"), true);
            foreach (var name in new[] {
                "windivert_part.discord_media.txt", "windivert_part.quic_initial_ietf.txt"
            })
                File.Copy(Path.Combine(source, "init.d", "windivert.filter.examples", name), Path.Combine(destination, "filters", name), true);
            File.WriteAllText(Path.Combine(destination, "version.txt"), version + Environment.NewLine, new UTF8Encoding(false));
        }

        private static void ReplaceDirectory(string source, string destination)
        {
            var parent = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(parent);
            var staged = destination + ".new";
            var backup = destination + ".previous";
            if (Directory.Exists(staged)) Directory.Delete(staged, true);
            CopyDirectory(source, staged);
            if (!IsReady(staged)) throw new InvalidOperationException("Staged Zapret 2 package is incomplete.");
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(destination)) Directory.Move(destination, backup);
            try
            {
                Directory.Move(staged, destination);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
            }
            catch
            {
                if (!Directory.Exists(destination) && Directory.Exists(backup)) Directory.Move(backup, destination);
                throw;
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            foreach (var directory in Directory.GetDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static WebClient CreateClient()
        {
            var client = new TimedWebClient(15000) { Proxy = null };
            client.Headers["User-Agent"] = "ProxyZapret/" + UpdateManager.Version;
            return client;
        }
    }

    internal static class ZapretRuleManager
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/runetfreedom/russia-v2ray-rules-dat/releases/latest";
        private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

        public static string EnsureCurrent(string root, string writableRoot, string runtime, string singBox)
        {
            var bundledRules = Path.Combine(root, "config", "zapret2-ipset.txt");
            var bundledVersion = ReadText(Path.Combine(root, "config", "zapret2-rules-version.txt"));
            if (!File.Exists(bundledRules)) throw new FileNotFoundException("Bundled Zapret 2 IP rules are missing.", bundledRules);
            var rulesRoot = Path.Combine(writableRoot, "zapret2", "rules");
            Directory.CreateDirectory(rulesRoot);
            var activeRules = Path.Combine(rulesRoot, "ipset-ru-blocked.txt");
            var activeVersionPath = Path.Combine(rulesRoot, "version.txt");
            var activeVersion = ReadText(activeVersionPath);
            if (!File.Exists(activeRules) || String.CompareOrdinal(bundledVersion, activeVersion) > 0)
            {
                File.Copy(bundledRules, activeRules, true);
                File.WriteAllText(activeVersionPath, bundledVersion, new UTF8Encoding(false));
            }

            try
            {
                var checkPath = Path.Combine(runtime, "zapret2-rules-check.txt");
                DateTime lastCheck;
                if (!File.Exists(checkPath) || !DateTime.TryParse(ReadText(checkPath), out lastCheck) ||
                    DateTime.UtcNow - lastCheck.ToUniversalTime() >= CheckInterval)
                {
                    File.WriteAllText(checkPath, DateTime.UtcNow.ToString("o"), new UTF8Encoding(false));
                    TryUpdate(activeRules, activeVersionPath, runtime, singBox);
                }
            }
            catch (Exception exception)
            {
                PrivateDiagnostics.Emit("core-warning", "Zapret 2 rule update failed: " + exception.Message);
            }
            return activeRules;
        }

        private static void TryUpdate(string activeRules, string versionPath, string runtime, string singBox)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            Dictionary<string, object> release;
            using (var client = CreateClient())
                release = json.Deserialize<Dictionary<string, object>>(client.DownloadString(LatestReleaseApi));
            var version = Convert.ToString(release["tag_name"]);
            if (String.CompareOrdinal(version, ReadText(versionPath)) <= 0) return;
            string archiveUrl = null;
            foreach (var value in (IEnumerable)release["assets"])
            {
                var asset = (Dictionary<string, object>)value;
                if (String.Equals(Convert.ToString(asset["name"]), "sing-box.zip", StringComparison.OrdinalIgnoreCase))
                    archiveUrl = Convert.ToString(asset["browser_download_url"]);
            }
            if (String.IsNullOrWhiteSpace(archiveUrl)) throw new InvalidOperationException("RunetFreedom sing-box rules asset is missing.");

            var updateRoot = Path.Combine(runtime, "zapret2-rules-update");
            if (Directory.Exists(updateRoot)) Directory.Delete(updateRoot, true);
            Directory.CreateDirectory(updateRoot);
            var archive = Path.Combine(updateRoot, "sing-box.zip");
            using (var client = CreateClient()) client.DownloadFile(archiveUrl, archive);
            var extracted = Path.Combine(updateRoot, "extracted");
            ZipFile.ExtractToDirectory(archive, extracted);
            var source = Directory.GetFiles(extracted, "geoip-ru-blocked.srs", SearchOption.AllDirectories).FirstOrDefault();
            if (source == null) throw new InvalidOperationException("RunetFreedom archive does not contain geoip-ru-blocked.srs.");
            var decompiled = Path.Combine(updateRoot, "geoip-ru-blocked.json");
            var info = new ProcessStartInfo
            {
                FileName = singBox,
                Arguments = "rule-set decompile " + Quote(source) + " -o " + Quote(decompiled),
                WorkingDirectory = rootDirectory(singBox),
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var process = Process.Start(info))
            {
                process.WaitForExit(60000);
                if (!process.HasExited || process.ExitCode != 0) throw new InvalidOperationException("Unable to decompile updated IP rules.");
            }
            var data = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(decompiled, Encoding.UTF8));
            var cidrs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ruleValue in (IEnumerable)data["rules"])
            {
                var rule = (Dictionary<string, object>)ruleValue;
                object values;
                if (!rule.TryGetValue("ip_cidr", out values)) continue;
                foreach (var cidr in (IEnumerable)values) cidrs.Add(Convert.ToString(cidr));
            }
            if (cidrs.Count < 1000) throw new InvalidOperationException("Updated IP rule set is unexpectedly small.");
            var staged = activeRules + ".new";
            File.WriteAllLines(staged, cidrs, new UTF8Encoding(false));
            File.Copy(staged, activeRules, true);
            File.Delete(staged);
            File.WriteAllText(versionPath, version, new UTF8Encoding(false));
            PrivateDiagnostics.Emit("subscription", "Zapret 2 IP rules updated to " + version);
        }

        private static string rootDirectory(string path)
        {
            return Path.GetDirectoryName(path);
        }

        private static string ReadText(string path)
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : "";
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static WebClient CreateClient()
        {
            var client = new WebClient { Proxy = null };
            client.Headers["User-Agent"] = "ProxyZapret-Rules/" + UpdateManager.Version;
            return client;
        }
    }

#endif
    internal sealed class ClientController
    {
        private static readonly string[] ManagedRuleSetTags = {
            "ru-blocked-domains-all", "ru-blocked-ip", "service-discord", "service-telegram",
            "service-telegram-ip", "service-meta", "service-instagram", "service-youtube",
            "service-roblox", "service-twitter", "service-twitter-ip", "service-tiktok", "service-whatsapp"
        };
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        private readonly string root;
        private readonly string writableRoot;
        private readonly string runtime;
        private string core;
        private readonly CoreUpdates coreUpdates;
        private readonly string settingsPath;
        private readonly string settingsExamplePath;
        private readonly string rulesPath;
        private readonly string sampleSubscriptionPath;
        private readonly string cachePath;
        private readonly string base64CachePath;
        private readonly string statePath;
        private readonly string generatedConfigPath;
        private readonly string rulesCachePath;
        private List<Dictionary<string, object>> preferredUriNodes = new List<Dictionary<string, object>>();
        private readonly object logLock = new object();
        private Process coreProcess;
        private WebProxy readinessProxy;
#if !PROXY_ONLY
        private volatile Process expectedZapretExit;
#endif
        private ConnectionMode selectedMode = ConnectionMode.Proxy;
        private ConnectionMode activeMode = ConnectionMode.Proxy;
        private long trafficBaselineBytes;
        private long lastTrafficBytes;
        private DateTime lastTrafficSampleUtc = DateTime.MinValue;
        private DateTime nextRefreshAttemptUtc = DateTime.MinValue;

        public event EventHandler RunningStateChanged;

        public ClientController()
        {
            root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            writableRoot = GetWritableRoot(root);
            runtime = Path.Combine(writableRoot, "runtime");
            core = Path.Combine(root, "core", "sing-box.exe");
            settingsPath = Path.Combine(writableRoot, "config", "settings.local.json");
            settingsExamplePath = Path.Combine(root, "config", "settings.example.json");
            rulesPath = Path.Combine(root, "config", "routing-rules.json");
            sampleSubscriptionPath = Path.Combine(root, "config", "sample-subscription.json");
            cachePath = Path.Combine(runtime, "subscription-cache.json");
            base64CachePath = Path.Combine(runtime, "subscription-cache.base64");
            statePath = Path.Combine(runtime, "state.json");
            generatedConfigPath = Path.Combine(runtime, "sing-box.generated.json");
            rulesCachePath = Path.Combine(runtime, "rules-cache.db");
            Initialize();
            coreUpdates = new CoreUpdates(runtime, core, UpdateManager.Version);
            selectedMode = LoadSelectedMode();
        }

        private static string GetWritableRoot(string root)
        {
            if (File.Exists(Path.Combine(root, "config", "settings.local.json")))
                return root;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "ProxyZapret"
            );
        }

        public bool IsRunning
        {
            get
            {
                if (coreProcess == null) return false;
                try { return !coreProcess.HasExited; }
                catch { return false; }
            }
        }

        public ConnectionMode SelectedMode
        {
            get { return selectedMode; }
        }

        public ConnectionMode ActiveMode
        {
            get { return IsRunning ? activeMode : selectedMode; }
        }

        public void SelectMode(ConnectionMode mode)
        {
            if (IsRunning) throw new InvalidOperationException("Disconnect before changing the mode.");
            selectedMode = mode;
            var state = LoadState();
#if PROXY_ONLY
            if(mode!=ConnectionMode.Proxy)throw new ArgumentException("Unsupported connection mode.");
            state["selectedMode"] = "proxy";
#else
            state["selectedMode"] = mode == ConnectionMode.Zapret2 ? "zapret2" : "proxy";
#endif
            SaveJson(statePath, state);
            PrivateDiagnostics.Emit("windows", "Connection mode selected: " + ModeName(mode));
        }

        public void Start()
        {
            if (IsRunning) return;
            DisposeExitedProcess();
#if !PROXY_ONLY
            if (selectedMode == ConnectionMode.Zapret2)
            {
                StartZapret2();
                return;
            }
#endif

            activeMode = ConnectionMode.Proxy;
            PrivateDiagnostics.Emit("windows", "Starting Proxy mode");
            var settings = LoadObject(settingsPath);
            Action commit;
            var subscription = FetchSubscription(settings, true, out commit);
            var config = BuildConfig(settings, subscription);
            readinessProxy = CreateReadinessProxy(config);
            SaveJson(generatedConfigPath, config);
            CheckConfig(generatedConfigPath);
            StartVerifiedCore(generatedConfigPath, settings);
            CommitVerifiedSubscription(commit);
            ResetTrafficCounters();
            PrivateDiagnostics.Emit("windows", "Proxy core is active");
            EmitTrafficSnapshot();
            RaiseRunningStateChanged();
        }

        public void Stop()
        {
            if (!IsRunning)
            {
                DisposeExitedProcess();
                return;
            }
            PrivateDiagnostics.Emit("windows", "Stopping " + ModeName(activeMode));
            try
            {
#if !PROXY_ONLY
                if (activeMode == ConnectionMode.Zapret2)
                {
                    expectedZapretExit = coreProcess;
                    ZapretDriverManager.StopOwnedProcess(coreProcess);
                    WriteZapretStopStatus();
                }
                else
#endif
                    coreProcess.Kill();
                if (!coreProcess.WaitForExit(5000))
                    throw new TimeoutException("The proxy core did not stop within 5 seconds. Retry disconnecting.");
            }
            finally
            {
                // Retain a live handle on failure so the user can retry stopping it.
                if (coreProcess != null && coreProcess.HasExited)
                {
                    coreProcess.Dispose();
                    coreProcess = null;
                }
                EmitTrafficSnapshot();
                if (!IsRunning) PrivateDiagnostics.Emit("windows", ModeName(activeMode) + " stopped");
                RaiseRunningStateChanged();
            }
        }

#if !PROXY_ONLY
        private void WriteZapretStopStatus()
        {
            try
            {
                Directory.CreateDirectory(runtime);
                File.WriteAllText(
                    Path.Combine(runtime, "zapret2-stop-status.txt"),
                    "stopped-owned-process" + Environment.NewLine,
                    new UTF8Encoding(false)
                );
            }
            catch { }
        }

#endif
        public void RefreshIfDue()
        {
            if (!IsRunning) return;
            EmitTrafficSnapshot();
#if !PROXY_ONLY
            if (activeMode == ConnectionMode.Zapret2) return;
#endif
            var settings = LoadObject(settingsPath);
            var state = LoadState();
            var lastRefresh = DateTime.MinValue;
            object rawRefresh;
            if (state.TryGetValue("lastSubscriptionRefreshUtc", out rawRefresh) && rawRefresh != null)
                DateTime.TryParse(Convert.ToString(rawRefresh), out lastRefresh);
            var minutes = Convert.ToInt32(settings["subscriptionRefreshMinutes"]);
            if (DateTime.UtcNow < nextRefreshAttemptUtc ||
                DateTime.UtcNow < lastRefresh.ToUniversalTime().AddMinutes(minutes)) return;
            nextRefreshAttemptUtc = DateTime.UtcNow.AddMinutes(5);

            Action commit;
            var subscription = FetchSubscription(settings, false, out commit);
            var config = BuildConfig(settings, subscription);
            if (readinessProxy == null) readinessProxy = CreateReadinessProxy(config);
            else AddReadinessInbound(config, readinessProxy);
            var candidate = Path.Combine(runtime, "sing-box.candidate.json");
            SaveJson(candidate, config);
            CheckConfig(candidate);
            if (File.ReadAllText(candidate) == File.ReadAllText(generatedConfigPath))
            {
                File.Delete(candidate);
                CommitVerifiedSubscription(commit);
                return;
            }

            var previous = File.ReadAllText(generatedConfigPath);
            var replacement = File.ReadAllText(candidate);
            File.Delete(candidate);
            PrivateDiagnostics.Emit("subscription", "Managed subscription changed; restarting core");
            Stop();
            try
            {
                SaveSubscriptionCache(generatedConfigPath, replacement);
                StartVerifiedCore(generatedConfigPath, settings);
            }
            catch
            {
                SaveSubscriptionCache(generatedConfigPath, previous);
                StartVerifiedCore(generatedConfigPath, settings);
                throw;
            }
            CommitVerifiedSubscription(commit);
            ResetTrafficCounters();
        }

        private ConnectionMode LoadSelectedMode()
        {
#if !PROXY_ONLY
            try
            {
                var state = LoadState();
                object value;
                if (state.TryGetValue("selectedMode", out value) &&
                    String.Equals(Convert.ToString(value), "zapret2", StringComparison.OrdinalIgnoreCase))
                    return ConnectionMode.Zapret2;
            }
            catch { }
#endif
            return ConnectionMode.Proxy;
        }

        private static string ModeName(ConnectionMode mode)
        {
#if PROXY_ONLY
            return "Proxy";
#else
            return mode == ConnectionMode.Zapret2 ? "Zapret 2" : "Proxy";
#endif
        }

        private void DisposeExitedProcess()
        {
            DisposeExitedProcess(ref coreProcess);
        }

        private static void DisposeExitedProcess(ref Process process)
        {
            if (process == null) return;
            try
            {
                if (!process.HasExited) return;
                process.Dispose();
            }
            catch { }
            process = null;
        }

#if !PROXY_ONLY
        private void StartZapret2()
        {
            PrivateDiagnostics.Emit("windows", "Starting Zapret 2 mode");
            UpdateManager.EnsureDataPayload();
            var installation = ZapretComponentManager.EnsureReady(root, writableRoot, runtime);
            var hostlist = BuildZapretHostlist();
            var telegramIpSet = GetBundledZapretIpSet("zapret2-telegram-ipset.txt");
            var whatsappIpSet = GetBundledZapretIpSet("zapret2-whatsapp-ipset.txt");
            var arguments = BuildZapretArguments(installation.Root, hostlist, telegramIpSet, whatsappIpSet);
            ValidateZapretDnsIsolation(arguments);
            PrivateDiagnostics.Emit(
                "windows",
                "Zapret 2 strategy prepared: " + File.ReadLines(hostlist).Count() +
                " domains, DNS bypassed"
            );

            var executable = Path.Combine(installation.Root, "bin", "winws2.exe");
            PrepareZapretLog("zapret2.log");
            PrepareZapretLog("zapret2.error.log");
            var info = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = String.Join(" ", arguments),
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            try
            {
                var readySignal = new System.Threading.Tasks.TaskCompletionSource<bool>();
                DataReceivedEventHandler readyHandler = delegate(object sender, DataReceivedEventArgs args)
                {
                    if (args.Data != null &&
                        args.Data.IndexOf("PROXYZAPRET_READY", StringComparison.Ordinal) >= 0)
                        readySignal.TrySetResult(true);
                };
                coreProcess = Process.Start(info);
                CoreProcessLifetime.Attach(coreProcess);
                coreProcess.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) { AppendRawLog("zapret2.log", args.Data); };
                coreProcess.OutputDataReceived += readyHandler;
                coreProcess.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) { AppendRawLog("zapret2.error.log", args.Data); };
                var observedProcess = coreProcess;
                coreProcess.Exited += delegate
                {
                    readySignal.TrySetResult(false);
                    HandleZapretExit(observedProcess);
                };
                coreProcess.EnableRaisingEvents = true;
                coreProcess.BeginOutputReadLine();
                coreProcess.BeginErrorReadLine();
                var ready = readySignal.Task.Wait(30000) && readySignal.Task.Result;
                coreProcess.OutputDataReceived -= readyHandler;
                if (coreProcess.HasExited)
                    throw new InvalidOperationException("Zapret 2 failed to start (exit code " + coreProcess.ExitCode + ").");
                if (!ready)
                    throw new TimeoutException("Zapret 2 initialization timed out.");
            }
            catch
            {
                if (coreProcess != null)
                {
                    expectedZapretExit = coreProcess;
                    try { ZapretDriverManager.StopOwnedProcess(coreProcess); }
                    catch { }
                    if (coreProcess.HasExited)
                    {
                        coreProcess.Dispose();
                        coreProcess = null;
                    }
                }
                throw;
            }
            activeMode = ConnectionMode.Zapret2;
            ResetTrafficCounters();
            PrivateDiagnostics.Emit("windows", "Zapret 2 core is active, component " + installation.Version);
            EmitTrafficSnapshot();
            RaiseRunningStateChanged();
        }

        private string BuildZapretHostlist()
        {
            var rules = LoadObject(rulesPath);
            EnsureRuleDefaults(rules);
            var domains = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in AsList(rules["domainSuffixes"]))
            {
                var domain = Convert.ToString(value).Trim().TrimStart('.');
                if (!String.IsNullOrWhiteSpace(domain)) domains.Add(domain);
            }
            if (domains.Count == 0) throw new InvalidOperationException("Zapret 2 domain list is empty.");
            var path = Path.Combine(runtime, "zapret2-hostlist.txt");
            var managedHostlist = Path.Combine(root, "config", "zapret2-hostlist.txt");
            if (!File.Exists(managedHostlist))
                throw new FileNotFoundException("Bundled Zapret 2 domain rules are missing.", managedHostlist);
            File.Copy(managedHostlist, path, true);
            AppendZapretDomains(path, domains);
            return path;
        }

        private static void AppendZapretDomains(string path, IEnumerable<string> domains)
        {
            using (var stream = File.OpenRead(path))
            {
                if (stream.Length > 0)
                {
                    stream.Seek(-1, SeekOrigin.End);
                    var last = stream.ReadByte();
                    if (last != '\n' && last != '\r')
                    {
                        stream.Close();
                        File.AppendAllText(path, Environment.NewLine, new UTF8Encoding(false));
                    }
                }
            }
            File.AppendAllLines(path, domains, new UTF8Encoding(false));
        }

        private string BuildZapretIpSet()
        {
            var rules = LoadObject(rulesPath);
            EnsureRuleDefaults(rules);
            var networks = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var managedIpSet = ZapretRuleManager.EnsureCurrent(root, writableRoot, runtime, core);
            if (File.Exists(managedIpSet))
            {
                foreach (var line in File.ReadAllLines(managedIpSet, Encoding.UTF8))
                {
                    var network = line.Trim();
                    if (!String.IsNullOrWhiteSpace(network) && !network.StartsWith("#")) networks.Add(network);
                }
            }
            foreach (var value in AsList(rules["ipCidrs"]))
            {
                var network = Convert.ToString(value).Trim();
                if (!String.IsNullOrWhiteSpace(network)) networks.Add(network);
            }
            var path = Path.Combine(runtime, "zapret2-ipset.txt");
            File.WriteAllLines(path, networks, new UTF8Encoding(false));
            return path;
        }

        private string GetBundledZapretIpSet(string fileName)
        {
            var path = Path.Combine(root, "config", fileName);
            if (!File.Exists(path))
                throw new FileNotFoundException("Bundled Zapret 2 service rules are missing.", path);
            return path;
        }

        private static string[] BuildZapretArguments(
            string installationRoot,
            string hostlist,
            string telegramIpSet,
            string whatsappIpSet,
            string[] tlsDesync = null,
            string[] serviceDesync = null)
        {
            var lua = Path.Combine(installationRoot, "lua");
            var files = Path.Combine(installationRoot, "files");
            var filters = Path.Combine(installationRoot, "filters");
            var arguments = new List<string> {
                "--wf-tcp-out=80,443,1080,2053,2083,2087,2096,5222,5242,8443",
                "--wf-udp-out=443",
                "--wf-filter-lan=1",
                ZapretDnsExclusion,
                AtFile("--lua-init", Path.Combine(lua, "zapret-lib.lua")),
                AtFile("--lua-init", Path.Combine(lua, "zapret-antidpi.lua")),
                "--lua-init=\"fake_default_tls = tls_mod(fake_default_tls,'rnd,rndsni')\"",
                "--lua-init=\"DLOG_CONDUP('PROXYZAPRET_READY')\"",
                "--blob=quic_google:@" + Quote(Path.Combine(files, "quic_initial_www_google_com.bin")),
                "--blob=tls_google:@" + Quote(Path.Combine(files, "tls_clienthello_www_google_com.bin")),
                // Capture only discovery packets; media and unrelated UDP pass untouched.
                "--wf-raw-part=\"outbound and udp and udp.PayloadLength=74 and udp.Payload32[0]=0x00010046\"",
                "--wf-raw-part=\"outbound and udp and udp.PayloadLength>=20 and udp.Payload16[0]=0x0001 and udp.Payload32[1]=0x2112a442\"",
                AtFile("--wf-raw-part", Path.Combine(filters, "windivert_part.quic_initial_ietf.txt"))
            };
            var dedicatedDesync = serviceDesync ?? new[] {
                "--lua-desync=send:repeats=2",
                "--lua-desync=syndata:blob=tls_google",
                "--lua-desync=multidisorder:pos=1,midsld"
            };
            arguments.AddRange(new[] {
                "--filter-tcp=80,443,5222", "--ipset=" + Quote(telegramIpSet),
                "--out-range=-n8", "--payload=all"
            });
            arguments.AddRange(dedicatedDesync);
            arguments.Add("--new");
            arguments.AddRange(new[] {
                "--filter-tcp=80,443,5222,5242", "--ipset=" + Quote(whatsappIpSet),
                "--out-range=-n8", "--payload=all"
            });
            arguments.AddRange(dedicatedDesync);
            arguments.AddRange(new[] {
                "--new",
                "--filter-tcp=80", "--filter-l7=http", "--hostlist=" + Quote(hostlist),
                "--out-range=-d10", "--payload=http_req",
                "--lua-desync=fake:blob=fake_default_http:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:tcp_md5",
                "--lua-desync=fakedsplit:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:tcp_md5",
                "--new",
                "--filter-tcp=443,1080,2053,2083,2087,2096,5222,8443", "--filter-l7=tls", "--hostlist=" + Quote(hostlist),
                "--out-range=-d10", "--payload=tls_client_hello"
            });
            arguments.AddRange(tlsDesync ?? new[] {
                "--lua-desync=multidisorder:pos=1,midsld"
            });
            arguments.AddRange(new[] {
                "--new",
                "--filter-udp=443", "--filter-l7=quic", "--hostlist=" + Quote(hostlist),
                "--payload=quic_initial", "--lua-desync=fake:blob=quic_google:repeats=11",
                "--new",
                "--filter-l7=discord",
                "--payload=discord_ip_discovery",
                "--lua-desync=fake:blob=0x00000000000000000000000000000000:repeats=6"
            });
            // STUN has no hostname: limit modification to service IP sets or Discord voice ports.
            foreach (var selector in new[] {
                "--ipset=" + Quote(telegramIpSet),
                "--ipset=" + Quote(whatsappIpSet),
                "--filter-udp=19294-19344,50000-50100"
            })
                arguments.AddRange(new[] {
                    "--new", selector, "--filter-l7=stun", "--payload=stun",
                    "--out-range=-d6",
                    "--lua-desync=fake:blob=0x00000000000000000000000000000000:repeats=6"
                });
            return arguments.ToArray();
        }

        private static string AtFile(string option, string path)
        {
            return option + "=@" + Quote(path);
        }

        private const string ZapretDnsExclusion = "--wf-raw-filter=\"(udp and udp.SrcPort!=53 and udp.DstPort!=53) or (tcp and tcp.SrcPort!=53 and tcp.DstPort!=53)\"";

        private static void ValidateZapretDnsIsolation(IEnumerable<string> arguments)
        {
            var options = arguments.ToArray();
            if (options.Any(value => value.StartsWith("--wf-raw-part=", StringComparison.OrdinalIgnoreCase)) &&
                (options.Count(value => value.StartsWith("--wf-raw-filter=", StringComparison.OrdinalIgnoreCase)) != 1 ||
                 !options.Contains(ZapretDnsExclusion)))
                throw new InvalidOperationException("Raw Zapret 2 filters require a global DNS exclusion.");
            foreach (var argument in options)
            {
                var value = argument.ToLowerInvariant();
                if (value.StartsWith("--wf-raw="))
                    throw new InvalidOperationException("Zapret 2 configuration must not intercept DNS.");
                foreach (var prefix in new[] { "--wf-udp-in=", "--wf-udp-out=", "--wf-tcp-in=", "--wf-tcp-out=" })
                {
                    if (value.StartsWith(prefix) && PortListContains(value.Substring(prefix.Length), 53))
                        throw new InvalidOperationException("Zapret 2 configuration must not intercept DNS.");
                }
            }
        }

        private static bool PortListContains(string ports, int port)
        {
            var excluded = ports.StartsWith("~");
            if (excluded) ports = ports.Substring(1);
            var matched = false;
            foreach (var item in ports.Split(','))
            {
                if (item == "*") { matched = true; continue; }
                var range = item.Split('-');
                int first, last;
                if (range.Length < 1 || range.Length > 2 || !Int32.TryParse(range[0], out first))
                    throw new InvalidOperationException("Invalid Zapret 2 port filter.");
                last = first;
                if (range.Length == 2 && !Int32.TryParse(range[1], out last))
                    throw new InvalidOperationException("Invalid Zapret 2 port range.");
                if (first < 0 || last > 65535 || first > last)
                    throw new InvalidOperationException("Invalid Zapret 2 port range.");
                matched |= first <= port && port <= last;
            }
            return excluded ? !matched : matched;
        }

        public static void RunZapret2SelfTest()
        {
            var controller = new ClientController();
            var installation = ZapretComponentManager.EnsureReady(controller.root, controller.writableRoot, controller.runtime);
            var hostlist = controller.BuildZapretHostlist();
            var telegramIpSet = controller.GetBundledZapretIpSet("zapret2-telegram-ipset.txt");
            var whatsappIpSet = controller.GetBundledZapretIpSet("zapret2-whatsapp-ipset.txt");
            var arguments = BuildZapretArguments(installation.Root, hostlist, telegramIpSet, whatsappIpSet);
            ValidateZapretDnsIsolation(arguments);
            if (!arguments.Contains("--wf-filter-lan=1"))
                throw new InvalidOperationException("Zapret 2 must exclude LAN traffic.");
            var dryRun = new ProcessStartInfo
            {
                FileName = Path.Combine(installation.Root, "bin", "winws2.exe"),
                Arguments = String.Join(" ", arguments) + " --wf-save=" +
                    Quote(Path.Combine(controller.runtime, "zapret2-windivert-filter.txt")) + " --dry-run",
                WorkingDirectory = Path.Combine(installation.Root, "bin"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(dryRun))
            {
                process.WaitForExit(15000);
                if (!process.HasExited || process.ExitCode != 0)
                    throw new InvalidOperationException("Zapret 2 rejected the generated strategy.");
            }
        }

        public static void RunZapret2TunnelTest()
        {
            var controller = new ClientController();
            var previous = controller.SelectedMode;
            try
            {
                controller.SelectMode(ConnectionMode.Zapret2);
                controller.Start();
                if (!controller.IsRunning) throw new InvalidOperationException("Zapret 2 process is not running.");
                var addresses = Dns.GetHostAddresses("example.com");
                if (addresses.Length == 0) throw new InvalidOperationException("DNS resolution failed in Zapret 2 mode.");
                EnsureFixedUrlReachable("https://example.com/");
            }
            finally
            {
                controller.Stop();
                controller.SelectMode(previous);
            }
        }

        public static void RunZapret2CoverageTest()
        {
            var controller = new ClientController();
            var installation = ZapretComponentManager.EnsureReady(controller.root, controller.writableRoot, controller.runtime);
            var hostlist = controller.BuildZapretHostlist();
            var telegramIpSet = controller.GetBundledZapretIpSet("zapret2-telegram-ipset.txt");
            var whatsappIpSet = controller.GetBundledZapretIpSet("zapret2-whatsapp-ipset.txt");
            var arguments = new List<string>(
                BuildZapretArguments(installation.Root, hostlist, telegramIpSet, whatsappIpSet));
            arguments.Add("--debug=1");
            ValidateZapretDnsIsolation(arguments);

            var output = new StringBuilder();
            var executable = Path.Combine(installation.Root, "bin", "winws2.exe");
            var info = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = String.Join(" ", arguments),
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var failures = new List<string>();
            var readySignal = new System.Threading.ManualResetEvent(false);
            using (var process = Process.Start(info))
            {
                DataReceivedEventHandler capture = delegate(object sender, DataReceivedEventArgs eventArgs)
                {
                    if (eventArgs.Data == null) return;
                    lock (output) output.AppendLine(eventArgs.Data);
                };
                DataReceivedEventHandler readyHandler = delegate(object sender, DataReceivedEventArgs eventArgs)
                {
                    if (eventArgs.Data != null &&
                        eventArgs.Data.IndexOf("PROXYZAPRET_READY", StringComparison.Ordinal) >= 0)
                        readySignal.Set();
                };
                process.OutputDataReceived += capture;
                process.OutputDataReceived += readyHandler;
                process.ErrorDataReceived += capture;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    if (process.HasExited) throw new InvalidOperationException("Zapret 2 coverage process exited early.");
                    if (!readySignal.WaitOne(30000))
                        throw new TimeoutException("Zapret 2 coverage process initialization timed out.");
                    process.OutputDataReceived -= readyHandler;
                    foreach (var probe in new[] {
                        new[] { "https://www.youtube.com/", "" },
                        new[] { "https://redirector.googlevideo.com/", "" },
                        new[] { "https://gateway.discord.gg/", "" },
                        new[] { "https://updates.discord.com/distributions/app/manifests/latest?channel=stable&platform=win&arch=x64", "" },
                        new[] { "https://www.instagram.com/", "www.instagram.com:443:157.240.205.174" },
                        new[] { "https://www.roblox.com/", "" },
                        new[] { "https://telegram.org/", "" },
                        new[] { "https://web.whatsapp.com/", "web.whatsapp.com:443:157.240.205.60" }
                    })
                    {
                        var url = probe[0];
                        try
                        {
                            EnsureFixedUrlReachable(url, probe[1]);
                            output.AppendLine("PROBE OK " + url);
                        }
                        catch (Exception exception)
                        {
                            failures.Add(url + ": " + exception.Message);
                            output.AppendLine("PROBE FAILED " + url + ": " + exception.Message);
                        }
                    }
                    System.Threading.Thread.Sleep(1500);
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        ZapretDriverManager.StopOwnedProcess(process);
                        File.WriteAllText(
                            Path.Combine(controller.runtime, "zapret2-stop-status.txt"),
                            "stopped-owned-process" + Environment.NewLine,
                            new UTF8Encoding(false)
                        );
                    }
                    process.WaitForExit(5000);
                }
            }
            readySignal.Close();
            File.WriteAllText(Path.Combine(controller.runtime, "zapret2-coverage.log"), output.ToString(), new UTF8Encoding(false));
            if (failures.Count > 0)
                throw new InvalidOperationException("Zapret 2 coverage failed: " + String.Join("; ", failures));
        }

        public static void RunZapret2SoakTest()
        {
            var controller = new ClientController();
            var previous = controller.SelectedMode;
            try
            {
                controller.SelectMode(ConnectionMode.Zapret2);
                controller.Start();
                for (var cycle = 1; cycle <= 12; cycle++)
                {
                    if (!controller.IsRunning)
                        throw new InvalidOperationException("Zapret 2 exited during soak cycle " + cycle + ".");
                    EnsureFixedUrlReachable("https://example.com/");
                    EnsureFixedUrlReachable("https://www.youtube.com/");
                    EnsureFixedUrlReachable("https://gateway.discord.gg/");
                    System.Threading.Thread.Sleep(10000);
                }
            }
            finally
            {
                if (controller.IsRunning) controller.Stop();
                controller.SelectMode(previous);
            }
        }

        public static void RunZapret2DiscordStrategyTest(string selectedStrategy)
        {
            var controller = new ClientController();
            var installation = ZapretComponentManager.EnsureReady(controller.root, controller.writableRoot, controller.runtime);
            var hostlist = controller.BuildZapretHostlist();
            var telegramIpSet = controller.GetBundledZapretIpSet("zapret2-telegram-ipset.txt");
            var whatsappIpSet = controller.GetBundledZapretIpSet("zapret2-whatsapp-ipset.txt");
            var candidates = new[] {
                new {
                    Name = "current-multidisorder",
                    Arguments = new[] { "--lua-desync=multidisorder:pos=1,midsld" }
                },
                new {
                    Name = "fake-autottl",
                    Arguments = new[] {
                        "--lua-desync=fake:blob=tls_google:ip_autottl=-1,3-20:ip6_autottl=-1,3-20:repeats=6:tcp_ack=-66000"
                    }
                },
                new {
                    Name = "syndata-multidisorder",
                    Arguments = new[] {
                        "--lua-desync=send:repeats=2",
                        "--lua-desync=syndata:blob=tls_google",
                        "--lua-desync=multidisorder:pos=1,host+2,sld+2,sld+5,sniext+1,sniext+2,endhost-2:seqovl=1"
                    }
                },
                new {
                    Name = "multidisorder-seqovl",
                    Arguments = new[] {
                        "--lua-desync=multidisorder:pos=1,midsld:seqovl=680:seqovl_pattern=tls_google:tcp_ack=-66000"
                    }
                },
                new {
                    Name = "multisplit-seqovl-568",
                    Arguments = new[] {
                        "--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_google"
                    }
                },
                new {
                    Name = "multisplit-seqovl-652",
                    Arguments = new[] {
                        "--lua-desync=multisplit:pos=2:seqovl=652:seqovl_pattern=tls_google"
                    }
                },
                new {
                    Name = "multisplit-seqovl-681",
                    Arguments = new[] {
                        "--lua-desync=multisplit:pos=1:seqovl=681:seqovl_pattern=tls_google"
                    }
                },
                new {
                    Name = "fakedsplit-badseq",
                    Arguments = new[] {
                        "--lua-desync=fakedsplit:pos=1:tcp_ack=-66000:repeats=10:ip_ttl=4:ip6_ttl=4"
                    }
                }
            };
            var report = new StringBuilder();
            foreach (var candidate in candidates)
            {
                if (!String.IsNullOrWhiteSpace(selectedStrategy) &&
                    !candidate.Name.Equals(selectedStrategy, StringComparison.OrdinalIgnoreCase))
                    continue;
                var arguments = BuildZapretArguments(
                    installation.Root,
                    hostlist,
                    telegramIpSet,
                    whatsappIpSet,
                    candidate.Arguments,
                    candidate.Arguments);
                ValidateZapretDnsIsolation(arguments);
                var readySignal = new System.Threading.ManualResetEvent(false);
                var info = new ProcessStartInfo
                {
                    FileName = Path.Combine(installation.Root, "bin", "winws2.exe"),
                    Arguments = String.Join(" ", arguments),
                    WorkingDirectory = Path.Combine(installation.Root, "bin"),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (var process = Process.Start(info))
                {
                    DataReceivedEventHandler readyHandler = delegate(object sender, DataReceivedEventArgs eventArgs)
                    {
                        if (eventArgs.Data != null &&
                            eventArgs.Data.IndexOf("PROXYZAPRET_READY", StringComparison.Ordinal) >= 0)
                            readySignal.Set();
                    };
                    process.OutputDataReceived += readyHandler;
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    try
                    {
                        if (!readySignal.WaitOne(30000) || process.HasExited)
                            throw new InvalidOperationException("engine did not become ready");
                        foreach (var probe in new[] {
                            "https://www.youtube.com/",
                            "https://discord.com/api/v10/gateway",
                            "https://web.telegram.org/",
                            "https://web.whatsapp.com/",
                            "https://www.instagram.com/",
                            "https://www.roblox.com/"
                        })
                        {
                            try
                            {
                                EnsureFixedUrlReachable(probe);
                                report.AppendLine(candidate.Name + "|" + probe + "=OK");
                            }
                            catch (Exception exception)
                            {
                                report.AppendLine(candidate.Name + "|" + probe + "=FAILED: " + exception.Message);
                            }
                        }
                    }
                    catch (Exception exception)
                    {
                        report.AppendLine(candidate.Name + "=FAILED: " + exception.Message);
                    }
                    finally
                    {
                        process.OutputDataReceived -= readyHandler;
                        if (!process.HasExited)
                            ZapretDriverManager.StopOwnedProcess(process);
                        process.WaitForExit(5000);
                        System.Threading.Thread.Sleep(5000);
                    }
                }
                readySignal.Close();
                try
                {
                    EnsureFixedUrlReachable("https://example.com/");
                    report.AppendLine(candidate.Name + "-network-after-stop=OK");
                }
                catch (Exception exception)
                {
                    report.AppendLine(candidate.Name + "-network-after-stop=FAILED: " + exception.Message);
                    break;
                }
            }
            File.WriteAllText(
                Path.Combine(controller.runtime, "zapret2-discord-strategy-test.log"),
                report.ToString(),
                new UTF8Encoding(false));
        }

#endif
        private static void EnsureFixedUrlReachable(string url, string resolvedEndpoint = null)
        {
            var resolveArgument = String.IsNullOrWhiteSpace(resolvedEndpoint)
                ? ""
                : "--resolve " + Quote(resolvedEndpoint) + " ";
            var info = new ProcessStartInfo
            {
                FileName = "curl.exe",
                Arguments = "-4 --noproxy \"*\" --connect-timeout 7 --max-time 12 " +
                    resolveArgument + "--range 0-65535 --silent --show-error --output NUL " +
                    "--write-out \"%{http_code}\" " + Quote(url),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(info))
            {
                if (!process.WaitForExit(15000))
                {
                    process.Kill();
                    process.WaitForExit(3000);
                    throw new TimeoutException("direct IPv4 probe timed out");
                }
                var statusText = process.StandardOutput.ReadToEnd().Trim();
                var error = process.StandardError.ReadToEnd().Trim();
                int statusCode;
                if (!Int32.TryParse(statusText, out statusCode) || statusCode < 100)
                    throw new InvalidOperationException(
                        "direct IPv4 probe for " + url + " exited " + process.ExitCode +
                        (String.IsNullOrWhiteSpace(error) ? "" : " (" + error + ")"));
            }
        }

        private void ResetTrafficCounters()
        {
            trafficBaselineBytes = ReadNetworkBytes();
            lastTrafficBytes = trafficBaselineBytes;
            lastTrafficSampleUtc = DateTime.UtcNow;
        }

        private void EmitTrafficSnapshot()
        {
            var now = DateTime.UtcNow;
            var current = ReadNetworkBytes();
            if (trafficBaselineBytes <= 0) ResetTrafficCounters();
            var elapsed = Math.Max(1.0, (now - lastTrafficSampleUtc).TotalSeconds);
            var speed = Math.Max(0, (long)((current - lastTrafficBytes) / elapsed));
            var sessionTraffic = Math.Max(0, current - trafficBaselineBytes);
            lastTrafficBytes = current;
            lastTrafficSampleUtc = now;
            PrivateDiagnostics.EmitTraffic(sessionTraffic, speed);
        }

        private static long ReadNetworkBytes()
        {
            long total = 0;
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.OperationalStatus != OperationalStatus.Up)
                        continue;
                    var stats = nic.GetIPv4Statistics();
                    total += Math.Max(0, stats.BytesReceived) + Math.Max(0, stats.BytesSent);
                }
            }
            catch { }
            return total;
        }

        public static void ExportCapturePlan()
        {
            var root = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
            var serializer = new JavaScriptSerializer();
            var rules = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(root, "config", "routing-rules.json")));
            EnsureRuleDefaults(rules);
            var plan = SelectiveRoutePlan.Compile(
                AsList(rules["domainSuffixes"]).Cast<object>().Select(Convert.ToString),
                AsList(rules["ipCidrs"]).Cast<object>().Select(Convert.ToString),
                AsList(rules["localDomainSuffixes"]).Cast<object>().Select(Convert.ToString),
                AsList(rules["processNames"]).Cast<object>().Select(Convert.ToString),
                ManagedRuleSetTags);
            var directory = Path.Combine(GetWritableRoot(root), "runtime");
            Directory.CreateDirectory(directory);
            var report = Object("scope", "Read-only selector coverage audit; not routing acceptance", "goalAchieved", false, "plan", plan);
            File.WriteAllText(Path.Combine(directory, "capture-plan.json"), serializer.Serialize(report), new UTF8Encoding(false));
        }

        public static void RunSelfTest()
        {
            var controller = new ClientController();
            var settings = controller.LoadObject(controller.settingsExamplePath);
            var subscription = controller.LoadObject(controller.sampleSubscriptionPath);
            var config = controller.BuildConfig(settings, subscription);
            controller.SaveJson(controller.generatedConfigPath, config);
            controller.CheckConfig(controller.generatedConfigPath);

            var route = AsObject(config["route"]);
            if (Convert.ToString(route["final"]) != "direct")
                throw new InvalidOperationException("Default route must remain direct.");
            var outbounds = AsList(config["outbounds"]);
            if (outbounds.Count != 4)
                throw new InvalidOperationException("Expected direct, primary, backup, and urltest outbounds.");
            if (((ICollection)route["rule_set"]).Count != 13)
                throw new InvalidOperationException("Expected complete and service-specific rule sets.");
            foreach (Dictionary<string, object> rule in AsList(route["rules"]))
            {
                object outbound;
                if (!rule.TryGetValue("outbound", out outbound) || Convert.ToString(outbound) != "managed-auto")
                    continue;
                if (!rule.ContainsKey("domain_suffix") && !rule.ContainsKey("ip_cidr") &&
                    !rule.ContainsKey("rule_set") && !rule.ContainsKey("process_name"))
                    throw new InvalidOperationException("Managed proxy route must have a traffic matcher.");
            }

            var uriSample = String.Join("\n", new[] {
                "ss://YWVzLTEyOC1nY206cGFzc3dvcmQ@127.0.0.1:8388#SS",
                "trojan://password@127.0.0.1:443?security=tls&sni=example.com#Trojan",
                "vless://00000000-0000-0000-0000-000000000000@127.0.0.1:443?security=reality&sni=example.com&pbk=public-key&sid=abcd&fp=chrome#Reality",
                "hysteria2://password@127.0.0.1:443?sni=example.com#Hysteria2"
            });
            var parsedNodes = controller.ParseStandardNodes(
                Convert.ToBase64String(Encoding.UTF8.GetBytes(uriSample))
            );
            if (parsedNodes.Count != 4 ||
                Convert.ToString(parsedNodes[0]["type"]) != "hysteria2" ||
                Convert.ToString(parsedNodes[1]["type"]) != "vless" ||
                Convert.ToString(parsedNodes[2]["type"]) != "trojan" ||
                Convert.ToString(parsedNodes[3]["type"]) != "shadowsocks")
                throw new InvalidOperationException("Expected extensible URI subscription import priority.");
        }

        public static void RunSubscriptionTest()
        {
            var controller = new ClientController();
            var settings = controller.LoadObject(controller.settingsPath);
            var subscription = controller.LoadSubscription(settings, true);
            var config = controller.BuildConfig(settings, subscription);
            controller.SaveJson(controller.generatedConfigPath, config);
            controller.CheckConfig(controller.generatedConfigPath);

            var managedNodes = controller.GetManagedNodes(subscription);
            if (managedNodes.Count < 1)
                throw new InvalidOperationException("Expected at least one managed Remnawave proxy node.");
        }

        public static void RunTunnelTest()
        {
            var controller = new ClientController();
            try
            {
                controller.Start();
                System.Threading.Thread.Sleep(8000);
                if (!controller.IsRunning)
                    throw new InvalidOperationException("Sing-box core exited during tunnel startup.");

                var resolved = Dns.GetHostAddresses("example.com");
                if (resolved.Length == 0)
                    throw new InvalidOperationException("DNS resolution failed while the tunnel was active.");
                EnsureFixedUrlReachable("https://example.com/");
                EnsureFixedUrlReachable("https://www.youtube.com/");
            }
            finally
            {
                controller.Stop();
            }
        }

        public static void RunUdpProxyTest()
        {
            var controller = new ClientController();
            var settings = controller.LoadObject(controller.settingsPath);
            var subscription = controller.LoadSubscription(settings, true);
            var results = new List<string>();
            var failures = new List<string>();

            foreach (var outbound in new[] { "managed-primary", "managed-backup" })
            {
                try
                {
                    var config = controller.BuildConfig(settings, subscription);
                    var route = AsObject(config["route"]);
                    var rules = new ArrayList((ICollection)route["rules"]);
                    rules.Insert(1, Object(
                        "network", "udp",
                        "ip_cidr", UdpProbeTargets.Select(target => target + "/32").ToArray(),
                        "port", 53,
                        "action", "route",
                        "outbound", outbound
                    ));
                    route["rules"] = rules;

                    var diagnosticPath = Path.Combine(controller.runtime, "sing-box.udp-test.json");
                    controller.SaveJson(diagnosticPath, config);
                    controller.CheckConfig(diagnosticPath);
                    controller.StartCore(diagnosticPath);
                    System.Threading.Thread.Sleep(2000);
                    if (!controller.IsRunning)
                        throw new InvalidOperationException("Sing-box core exited during UDP test for " + outbound + ".");
                    SendDnsProbe();
                    results.Add(outbound + "=OK");
                }
                catch (Exception exception)
                {
                    results.Add(outbound + "=FAILED: " + exception.Message);
                    failures.Add(outbound + ": " + exception.Message);
                }
                finally
                {
                    if (controller.IsRunning) controller.Stop();
                }
            }
            File.WriteAllLines(
                Path.Combine(controller.runtime, "udp-proxy-nodes.log"),
                results,
                new UTF8Encoding(false));
            if (failures.Count > 0)
                throw new InvalidOperationException("UDP proxy node checks failed. " + String.Join("; ", failures));
        }

        private static readonly string[] UdpProbeTargets = new[] { "1.1.1.1", "8.8.8.8", "9.9.9.9" };

        private static void SendDnsProbe()
        {
            var query = new byte[] {
                0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x07, (byte)'e', (byte)'x',
                (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
                0x03, (byte)'c', (byte)'o', (byte)'m', 0x00, 0x00,
                0x01, 0x00, 0x01
            };
            var errors = new List<string>();
            foreach (var target in UdpProbeTargets)
            {
                try
                {
                    using (var udp = new UdpClient())
                    {
                        udp.Client.ReceiveTimeout = 5000;
                        udp.Connect(target, 53);
                        udp.Send(query, query.Length);
                        IPEndPoint remote = null;
                        var response = udp.Receive(ref remote);
                        if (response.Length >= 12 && response[0] == 0x12 && response[1] == 0x34)
                            return;
                        errors.Add(target + ": invalid response");
                    }
                }
                catch (Exception exception)
                {
                    errors.Add(target + ": " + exception.Message);
                }
            }

            throw new InvalidOperationException("UDP DNS probe failed for all targets. " + String.Join("; ", errors));
        }

        private void Initialize()
        {
            Directory.CreateDirectory(runtime);
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
            DeleteLegacyCoreLogs();
            if (!File.Exists(settingsPath)) File.Copy(settingsExamplePath, settingsPath);
            LoadState();
            PrivateDiagnostics.Emit("windows", "Client controller initialized");
        }

        private Dictionary<string, object> LoadState()
        {
            foreach (var path in new[] { statePath, statePath + ".bak" })
            {
                Dictionary<string, object> state;
                try { state = LoadObject(path); }
                catch (IOException) { continue; }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                object hwid;
                if (state == null || !state.TryGetValue("hwid", out hwid) || String.IsNullOrWhiteSpace(Convert.ToString(hwid)))
                    continue;
                if (path != statePath || !File.Exists(statePath + ".bak")) SaveJson(statePath, state);
                return state;
            }
            var restored = new Dictionary<string, object>
            {
                { "hwid", Guid.NewGuid().ToString() },
                { "lastSubscriptionRefreshUtc", null }
            };
            SaveJson(statePath, restored);
            return restored;
        }

        private void DeleteLegacyCoreLogs()
        {
            foreach (var name in new[] { "sing-box.log", "sing-box.error.log" })
            {
                try
                {
                    var path = Path.Combine(runtime, name);
                    if (File.Exists(path)) File.Delete(path);
                }
                catch { }
            }
        }

        private Dictionary<string, object> LoadSubscription(Dictionary<string, object> settings, bool allowCached)
        {
            Action commit;
            var subscription = FetchSubscription(settings, allowCached, out commit);
            CommitVerifiedSubscription(commit);
            return subscription;
        }

        private static void CommitVerifiedSubscription(Action commit)
        {
            if (commit == null) return;
            try { commit(); }
            catch (IOException) { PrivateDiagnostics.Emit("core-warning", "Verified subscription could not be cached."); }
            catch (UnauthorizedAccessException) { PrivateDiagnostics.Emit("core-warning", "Verified subscription could not be cached."); }
        }

        private Dictionary<string, object> FetchSubscription(Dictionary<string, object> settings, bool allowCached, out Action commit)
        {
            commit = null;
            var url = Convert.ToString(settings["subscriptionUrl"]);
            if (String.IsNullOrWhiteSpace(url))
                throw new InvalidOperationException("Remnawave subscription URL is not configured.");

            Dictionary<string, object> cached;
            try
            {
                var state = LoadState();
                using (var client = new TimedWebClient(8000))
                {
                    client.Headers["User-Agent"] = "ProxyZapret/0.2 Windows";
                    client.Headers["x-hwid"] = Convert.ToString(state["hwid"]);
                    client.Headers["x-device-os"] = "Windows";
                    var payload = SubscriptionTransport.DownloadString(url, client.DownloadString);
                    var subscription = ParseSubscriptionPayload(payload);
                    preferredUriNodes = new List<Dictionary<string, object>>();
                    var standardPayload = IsJsonSubscription(payload)
                        ? FetchPreferredHysteriaNodes(url, Convert.ToString(state["hwid"]))
                        : payload.Trim();
                    var managed = GetManagedNodes(subscription);
                    commit = delegate
                    {
                        SaveSubscriptionCache(cachePath, json.Serialize(Object("outbounds", managed)));
                        if (standardPayload != null) SaveSubscriptionCache(base64CachePath, standardPayload);
                        else if (File.Exists(base64CachePath)) File.Delete(base64CachePath);
                        state["lastSubscriptionRefreshUtc"] = DateTime.UtcNow.ToString("o");
                        SaveJson(statePath, state);
                    };
                    return subscription;
                }
            }
            catch (WebException)
            {
                if (allowCached && TryLoadSubscriptionCache(out cached)) return cached;
                throw;
            }
        }

        private Dictionary<string, object> ParseSubscriptionPayload(string payload)
        {
            var text = (payload ?? "").TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (text.StartsWith("{", StringComparison.Ordinal))
            {
                try { return DeserializeObject(text); }
                catch (ArgumentException) { throw new InvalidOperationException("The subscription JSON response is invalid."); }
            }
            var nodes = ParseStandardNodes(text);
            if (nodes.Count == 0)
                throw new InvalidOperationException("The subscription response contains no supported proxy profiles.");
            return Object("outbounds", nodes);
        }

        private static bool IsJsonSubscription(string payload)
        {
            return (payload ?? "").TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith("{", StringComparison.Ordinal);
        }

        private bool TryLoadSubscriptionCache(out Dictionary<string, object> subscription)
        {
            preferredUriNodes = ReadStandardNodeCache();
            subscription = new Dictionary<string, object>();
            try
            {
                if (File.Exists(cachePath)) subscription = LoadObject(cachePath);
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            try
            {
                GetManagedNodes(subscription);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private List<Dictionary<string, object>> ReadStandardNodeCache()
        {
            try
            {
                if (File.Exists(base64CachePath))
                    return ParseStandardNodes(File.ReadAllText(base64CachePath, Encoding.UTF8));
            }
            catch (IOException) { }
            return new List<Dictionary<string, object>>();
        }

        private static void SaveSubscriptionCache(string path, string content)
        {
            // Replace only a fully flushed file, keeping the previous cache on write failure.
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private string FetchPreferredHysteriaNodes(string url, string hwid)
        {
            try
            {
                using (var client = new TimedWebClient(8000))
                {
                    client.Headers["User-Agent"] = "ProxyZapretBase64/0.4 Windows";
                    client.Headers["x-hwid"] = hwid;
                    client.Headers["x-device-os"] = "Windows";
                    var encoded = SubscriptionTransport.DownloadString(url, client.DownloadString).Trim();
                    var nodes = ParseStandardNodes(encoded);
                    if (nodes.Count == 0)
                        throw new InvalidOperationException("The standard subscription contains no supported proxy nodes.");
                    preferredUriNodes = nodes;
                    return encoded;
                }
            }
            catch
            {
                // A failed optional URI request must not override fresh JSON with stale profiles.
                return null;
            }
        }

        private List<Dictionary<string, object>> ParseStandardNodes(string encoded)
        {
            var result = new List<Dictionary<string, object>>();
            if (String.IsNullOrWhiteSpace(encoded)) return result;
            string decoded;
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            }
            catch (FormatException)
            {
                decoded = encoded;
            }

            foreach (var line in decoded.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var node = ParseStandardNode(line.Trim());
                    if (node != null) result.Add(node);
                }
                catch (ArgumentException) { }
                catch (FormatException) { }
            }
            return result.OrderBy(GetNodePriority).ToList();
        }

        private Dictionary<string, object> ParseStandardNode(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)) return null;
            switch (uri.Scheme.ToLowerInvariant())
            {
                case "hysteria2":
                case "hy2":
                    return ParseHysteriaNode(uri);
                case "vless":
                    return ParseVlessNode(uri);
                case "trojan":
                    return ParseTrojanNode(uri);
                case "ss":
                    return ParseShadowsocksNode(value);
                default:
                    return null;
            }
        }

        private Dictionary<string, object> ParseHysteriaNode(Uri uri)
        {
            if (!HasServerAndCredentials(uri)) return null;
            var query = ParseQuery(uri.Query);
            var node = Object(
                "type", "hysteria2",
                "tag", GetUriTag(uri, "hysteria2"),
                "server", uri.Host,
                "server_port", uri.Port,
                "password", Uri.UnescapeDataString(uri.UserInfo),
                "tls", BuildTls(query, true)
            );
            string value;
            if (query.TryGetValue("obfs", out value) && !String.IsNullOrWhiteSpace(value))
            {
                var obfs = Object("type", value);
                string password;
                if (query.TryGetValue("obfs-password", out password) && !String.IsNullOrWhiteSpace(password))
                    obfs["password"] = password;
                node["obfs"] = obfs;
            }
            return node;
        }

        private Dictionary<string, object> ParseVlessNode(Uri uri)
        {
            if (!HasServerAndCredentials(uri)) return null;
            var query = ParseQuery(uri.Query);
            var node = Object(
                "type", "vless",
                "tag", GetUriTag(uri, "vless"),
                "server", uri.Host,
                "server_port", uri.Port,
                "uuid", Uri.UnescapeDataString(uri.UserInfo)
            );
            string value;
            if (query.TryGetValue("flow", out value) && !String.IsNullOrWhiteSpace(value))
                node["flow"] = value;
            if (query.TryGetValue("packetEncoding", out value) && !String.IsNullOrWhiteSpace(value))
                node["packet_encoding"] = value;
            ApplyTlsAndTransport(node, query);
            return node;
        }

        private Dictionary<string, object> ParseTrojanNode(Uri uri)
        {
            if (!HasServerAndCredentials(uri)) return null;
            var query = ParseQuery(uri.Query);
            var node = Object(
                "type", "trojan",
                "tag", GetUriTag(uri, "trojan"),
                "server", uri.Host,
                "server_port", uri.Port,
                "password", Uri.UnescapeDataString(uri.UserInfo)
            );
            ApplyTlsAndTransport(node, query);
            return node;
        }

        private Dictionary<string, object> ParseShadowsocksNode(string value)
        {
            var fragmentIndex = value.IndexOf('#');
            var tag = fragmentIndex >= 0 ? Uri.UnescapeDataString(value.Substring(fragmentIndex + 1)) : "shadowsocks";
            var content = value.Substring(5, (fragmentIndex >= 0 ? fragmentIndex : value.Length) - 5);
            var queryIndex = content.IndexOf('?');
            if (queryIndex >= 0) content = content.Substring(0, queryIndex);

            string credentials;
            string hostAndPort;
            var separator = content.LastIndexOf('@');
            if (separator >= 0)
            {
                credentials = DecodeBase64Url(content.Substring(0, separator));
                hostAndPort = content.Substring(separator + 1);
            }
            else
            {
                var decoded = DecodeBase64Url(content);
                separator = decoded.LastIndexOf('@');
                if (separator < 0) return null;
                credentials = decoded.Substring(0, separator);
                hostAndPort = decoded.Substring(separator + 1);
            }
            var colon = credentials.IndexOf(':');
            Uri server;
            if (colon <= 0 || !Uri.TryCreate("ss://" + hostAndPort, UriKind.Absolute, out server) || server.Port <= 0)
                return null;
            return Object(
                "type", "shadowsocks",
                "tag", tag,
                "server", server.Host,
                "server_port", server.Port,
                "method", credentials.Substring(0, colon),
                "password", credentials.Substring(colon + 1)
            );
        }

        private void ApplyTlsAndTransport(Dictionary<string, object> node, Dictionary<string, string> query)
        {
            string security;
            query.TryGetValue("security", out security);
            if (String.Equals(security, "tls", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(security, "reality", StringComparison.OrdinalIgnoreCase))
                node["tls"] = BuildTls(query, true);

            string transportType;
            if (!query.TryGetValue("type", out transportType) || String.IsNullOrWhiteSpace(transportType) ||
                String.Equals(transportType, "tcp", StringComparison.OrdinalIgnoreCase)) return;
            var transport = Object("type", transportType);
            string value;
            if (String.Equals(transportType, "ws", StringComparison.OrdinalIgnoreCase))
            {
                if (query.TryGetValue("path", out value) && !String.IsNullOrWhiteSpace(value))
                    transport["path"] = value;
                if (query.TryGetValue("host", out value) && !String.IsNullOrWhiteSpace(value))
                    transport["headers"] = Object("Host", value);
            }
            else if (String.Equals(transportType, "grpc", StringComparison.OrdinalIgnoreCase) &&
                     query.TryGetValue("serviceName", out value) && !String.IsNullOrWhiteSpace(value))
                transport["service_name"] = value;
            node["transport"] = transport;
        }

        private Dictionary<string, object> BuildTls(Dictionary<string, string> query, bool enabled)
        {
            var tls = Object("enabled", enabled);
            string value;
            if (query.TryGetValue("sni", out value) && !String.IsNullOrWhiteSpace(value))
                tls["server_name"] = value;
            if (query.TryGetValue("insecure", out value))
                tls["insecure"] = IsTrue(value);
            if (query.TryGetValue("fp", out value) && !String.IsNullOrWhiteSpace(value))
                tls["utls"] = Object("enabled", true, "fingerprint", value);
            string security;
            if (query.TryGetValue("security", out security) &&
                String.Equals(security, "reality", StringComparison.OrdinalIgnoreCase))
            {
                var reality = Object("enabled", true);
                if (query.TryGetValue("pbk", out value) && !String.IsNullOrWhiteSpace(value))
                    reality["public_key"] = value;
                if (query.TryGetValue("sid", out value) && !String.IsNullOrWhiteSpace(value))
                    reality["short_id"] = value;
                tls["reality"] = reality;
            }
            return tls;
        }

        private static bool HasServerAndCredentials(Uri uri)
        {
            return !String.IsNullOrWhiteSpace(uri.Host) && uri.Port > 0 && !String.IsNullOrWhiteSpace(uri.UserInfo);
        }

        private static string GetUriTag(Uri uri, string fallback)
        {
            return String.IsNullOrWhiteSpace(uri.Fragment) ? fallback : Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
        }

        private static string DecodeBase64Url(string value)
        {
            var normalized = Uri.UnescapeDataString(value).Replace('-', '+').Replace('_', '/');
            normalized = normalized.PadRight(normalized.Length + (4 - normalized.Length % 4) % 4, '=');
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(normalized)); }
            catch { return Uri.UnescapeDataString(value); }
        }

        private static int GetNodePriority(Dictionary<string, object> node)
        {
            var type = Convert.ToString(node["type"]);
            if (type == "hysteria2") return 10;
            if (type == "vless") return 20;
            if (type == "trojan") return 30;
            if (type == "shadowsocks") return 40;
            return 100;
        }

        private static Dictionary<string, string> ParseQuery(string rawQuery)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in rawQuery.TrimStart('?').Split('&'))
            {
                if (String.IsNullOrWhiteSpace(part)) continue;
                var pieces = part.Split(new[] { '=' }, 2);
                var key = Uri.UnescapeDataString(pieces[0].Replace("+", " "));
                var value = pieces.Length == 2 ? Uri.UnescapeDataString(pieces[1].Replace("+", " ")) : "";
                result[key] = value;
            }
            return result;
        }

        private static bool IsTrue(string value)
        {
            return value == "1" || String.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        private Dictionary<string, object> BuildConfig(Dictionary<string, object> settings, Dictionary<string, object> subscription)
        {
            var rules = LoadObject(rulesPath);
            EnsureRuleDefaults(rules);
            var nodes = GetManagedNodes(subscription);
            var tags = nodes.Select(node => node["tag"]).ToArray();
            var ruleSetTags = ManagedRuleSetTags;
            var outbounds = new ArrayList
            {
                Object("type", "direct", "tag", "direct")
            };
            foreach (var node in nodes) outbounds.Add(node);
            outbounds.Add(Object(
                "type", "urltest",
                "tag", "managed-auto",
                "outbounds", tags,
                "url", settings["healthCheckUrl"],
                "interval", settings["healthCheckInterval"],
                "tolerance", Convert.ToInt32(settings["healthCheckToleranceMs"]),
                "interrupt_exist_connections", true
            ));

            var routeRules = new ArrayList {
                Object("action", "sniff"),
                Object("protocol", "dns", "ip_cidr", new object[] { "172.19.0.2/32" }, "action", "hijack-dns"),
                Object("protocol", "dns", "action", "route", "outbound", "direct"),
                Object("ip_is_private", true, "action", "route", "outbound", "direct"),
                Object("domain_suffix", rules["localDomainSuffixes"], "action", "route", "outbound", "direct"),
                Object("domain_regex", new object[] { "^[^.]+$" }, "action", "route", "outbound", "direct")
            };
            if (AsList(rules["domainSuffixes"]).Count > 0)
                routeRules.Add(Object("domain_suffix", rules["domainSuffixes"], "action", "route", "outbound", "managed-auto"));
            if (AsList(rules["ipCidrs"]).Count > 0)
                routeRules.Add(Object("ip_cidr", rules["ipCidrs"], "action", "route", "outbound", "managed-auto"));
            routeRules.Add(Object(
                "rule_set", ruleSetTags,
                "action", "route",
                "outbound", "managed-auto"
            ));
            if (AsList(rules["processNames"]).Count > 0)
                routeRules.Add(Object("process_name", rules["processNames"], "action", "route", "outbound", "managed-auto"));

            return Object(
                "log", Object("level", "info", "timestamp", true),
                "experimental", Object(
                    "cache_file", Object(
                        "enabled", true,
                        "path", rulesCachePath
                    )
                ),
                "dns", Object(
                    "servers", new object[] {
                        Object(
                            "type", "local",
                            "tag", "local-dns"
                        ),
                        Object(
                            "type", "https",
                            "tag", "public-dns",
                            "server", "1.1.1.1",
                            "server_port", 443,
                            "path", "/dns-query",
                            "tls", Object("enabled", true, "server_name", "cloudflare-dns.com")
                        )
                    },
                    "rules", new object[] {
                        Object("domain_suffix", rules["domainSuffixes"], "server", "public-dns"),
                        Object("rule_set", ruleSetTags, "server", "public-dns"),
                        Object("domain_suffix", rules["localDomainSuffixes"], "server", "local-dns"),
                        Object("domain_regex", new object[] { "^[^.]+$" }, "server", "local-dns")
                    },
                    "final", "local-dns",
                    "strategy", "ipv4_only",
                    "reverse_mapping", true
                ),
                "inbounds", new object[] {
                    Object(
                        "type", "tun",
                        "tag", "tun-in",
                        "interface_name", "ProxyZapret",
                        "address", new object[] { "172.19.0.1/30" },
                        "auto_route", true,
                        "strict_route", false,
                        "stack", "mixed"
                    )
                },
                "outbounds", outbounds,
                "route", Object(
                    "auto_detect_interface", true,
                    "default_domain_resolver", "local-dns",
                    "rule_set", new object[] {
                        RemoteRuleSet("ru-blocked-domains-all", "sing-box/rule-set-geosite/geosite-ru-blocked-all.srs"),
                        RemoteRuleSet("ru-blocked-ip", "sing-box/rule-set-geoip/geoip-ru-blocked.srs"),
                        RemoteRuleSet("service-discord", "sing-box/rule-set-geosite/geosite-discord.srs"),
                        RemoteRuleSet("service-telegram", "sing-box/rule-set-geosite/geosite-telegram.srs"),
                        RemoteRuleSet("service-telegram-ip", "sing-box/rule-set-geoip/geoip-telegram.srs"),
                        RemoteRuleSet("service-meta", "sing-box/rule-set-geosite/geosite-meta.srs"),
                        RemoteRuleSet("service-instagram", "sing-box/rule-set-geosite/geosite-instagram.srs"),
                        RemoteRuleSet("service-youtube", "sing-box/rule-set-geosite/geosite-youtube.srs"),
                        RemoteRuleSet("service-roblox", "sing-box/rule-set-geosite/geosite-roblox.srs"),
                        RemoteRuleSet("service-twitter", "sing-box/rule-set-geosite/geosite-twitter.srs"),
                        RemoteRuleSet("service-twitter-ip", "sing-box/rule-set-geoip/geoip-twitter.srs"),
                        RemoteRuleSet("service-tiktok", "sing-box/rule-set-geosite/geosite-tiktok.srs"),
                        RemoteRuleSet("service-whatsapp", "sing-box/rule-set-geosite/geosite-whatsapp.srs")
                    },
                    "rules", routeRules,
                    "final", "direct"
                )
            );
        }

        private static void EnsureRuleDefaults(Dictionary<string, object> rules)
        {
            if (!rules.ContainsKey("localDomainSuffixes"))
            {
                rules["localDomainSuffixes"] = new object[] {
                    "local", "lan", "home", "home.arpa", "localdomain", "localhost",
                    "intranet", "internal", "corp", "test",
                    "10.in-addr.arpa", "168.192.in-addr.arpa",
                    "16.172.in-addr.arpa", "17.172.in-addr.arpa", "18.172.in-addr.arpa",
                    "19.172.in-addr.arpa", "20.172.in-addr.arpa", "21.172.in-addr.arpa",
                    "22.172.in-addr.arpa", "23.172.in-addr.arpa", "24.172.in-addr.arpa",
                    "25.172.in-addr.arpa", "26.172.in-addr.arpa", "27.172.in-addr.arpa",
                    "28.172.in-addr.arpa", "29.172.in-addr.arpa", "30.172.in-addr.arpa",
                    "31.172.in-addr.arpa"
                };
            }

            if (!rules.ContainsKey("domainSuffixes")) rules["domainSuffixes"] = new object[0];
            if (!rules.ContainsKey("ipCidrs")) rules["ipCidrs"] = new object[0];
            if (!rules.ContainsKey("processNames")) rules["processNames"] = new object[0];
        }

        private List<Dictionary<string, object>> GetManagedNodes(Dictionary<string, object> subscription)
        {
            var excluded = new[] { "direct", "block", "dns", "selector", "urltest" };
            var nodes = new List<Dictionary<string, object>>();
            object rawOutbounds;
            var outbounds = subscription != null && subscription.TryGetValue("outbounds", out rawOutbounds)
                ? rawOutbounds as IEnumerable : null;
            IEnumerable items = preferredUriNodes.Count > 0
                ? (IEnumerable)preferredUriNodes
                : outbounds ?? new object[0];
            foreach (var item in items)
            {
                var node = item as Dictionary<string, object>;
                object rawType;
                if (node == null || !node.TryGetValue("type", out rawType) || excluded.Contains(Convert.ToString(rawType))) continue;
                var clone = DeserializeObject(json.Serialize(node));
                clone["tag"] = nodes.Count == 0 ? "managed-primary" : "managed-backup";
                if (Convert.ToString(clone["type"]) == "shadowsocks")
                    clone.Remove("network");
                nodes.Add(clone);
                if (nodes.Count == 2) break;
            }
            if (nodes.Count == 0) throw new InvalidOperationException("The subscription does not contain a supported proxy outbound.");
            return nodes;
        }

        private void CheckConfig(string path)
        {
            if (!IsRunning) core = coreUpdates.Select(path);
            if (!File.Exists(core)) throw new FileNotFoundException("Sing-box core is missing.", core);
            var result = RunCore(new[] { "check", "-c", Quote(path) }, false);
            if (result != 0) throw new InvalidOperationException("Sing-box rejected the generated configuration.");
        }

        private static WebProxy CreateReadinessProxy(Dictionary<string, object> config)
        {
            int port;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { port = ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
            var proxy = new WebProxy("http://127.0.0.1:" + port, false)
            {
                Credentials = new NetworkCredential("proxyzapret-check", Guid.NewGuid().ToString("N"))
            };
            AddReadinessInbound(config, proxy);
            return proxy;
        }

        private static void AddReadinessInbound(Dictionary<string, object> config, WebProxy proxy)
        {
            const string tag = "connection-check";
            var credentials = (NetworkCredential)proxy.Credentials;
            var inbounds = new ArrayList(AsList(config["inbounds"]));
            inbounds.Add(Object("type", "http", "tag", tag, "listen", "127.0.0.1",
                "listen_port", proxy.Address.Port, "users", new[] {
                    Object("username", credentials.UserName, "password", credentials.Password)
                }));
            config["inbounds"] = inbounds;
            var route = AsObject(config["route"]);
            var rules = new ArrayList(AsList(route["rules"]));
            rules.Insert(0, Object("inbound", new[] { tag }, "action", "route", "outbound", "managed-auto"));
            route["rules"] = rules;
        }

        private static bool WaitForProxy(Func<bool> running, Func<bool> probe, int timeoutMilliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                if (!running()) return false;
                if (probe()) return running();
                if (elapsed.ElapsedMilliseconds < timeoutMilliseconds)
                    System.Threading.Thread.Sleep(500);
            } while (elapsed.ElapsedMilliseconds < timeoutMilliseconds);
            return false;
        }

        private void StartVerifiedCore(string path, Dictionary<string, object> settings)
        {
            var url = new Uri(Convert.ToString(settings["healthCheckUrl"]));
            if (url.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("The proxy connection check requires HTTPS.");
            StartCore(path);
            try
            {
                if (!WaitForProxy(() => IsRunning, () => CheckProxyResponse(url, readinessProxy), 25000))
                    throw new InvalidOperationException("No proxy node passed the connection check. Check your network and try again.");
                try { coreUpdates.Confirm(core); }
                catch { PrivateDiagnostics.Emit("core-update", "Verified core update confirmation could not be saved."); }
            }
            catch
            {
                Stop();
                throw;
            }
        }

        private static bool CheckProxyResponse(Uri url, WebProxy proxy)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Proxy = proxy;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Timeout = 5000;
            request.ReadWriteTimeout = 5000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                    return response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.NoContent;
            }
            catch (WebException exception)
            {
                if (exception.Response != null) exception.Response.Dispose();
                return false;
            }
        }

        private void StartCore(string path)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var attemptedCore = core;
                try
                {
                    coreProcess = StartManagedCore(path, "sing-box.log", "sing-box.error.log");
                    if (coreProcess.WaitForExit(2000))
                        throw new InvalidOperationException("Sing-box exited during startup.");
                    return;
                }
                catch
                {
                    if (coreProcess != null)
                    {
                        try { if (!coreProcess.HasExited) { coreProcess.Kill(); coreProcess.WaitForExit(5000); } }
                        finally { coreProcess.Dispose(); coreProcess = null; }
                    }
                    coreUpdates.Reject(attemptedCore);
                    core = coreUpdates.Select(path);
                    if (String.Equals(core, attemptedCore, StringComparison.OrdinalIgnoreCase)) throw;
                    PrivateDiagnostics.Emit("core-update", "New core failed startup; restoring a compatible previous core.");
                    CheckConfig(path);
                }
            }
            throw new InvalidOperationException("No compatible sing-box core could start.");
        }

        public void PrepareCoreUpdate()
        {
            try
            {
                var settings = LoadObject(settingsPath);
                object url;
                if (settings.TryGetValue("updateManifestUrl", out url))
                    coreUpdates.Queue(Convert.ToString(url), delegate(string message) { PrivateDiagnostics.Emit("core-update", message); });
            }
            catch { /* Update failure must not prevent connecting with the existing core. */ }
        }

        private Process StartManagedCore(string path, string outputLog, string errorLog)
        {
            var info = CreateCoreStartInfo(new[] { "run", "-c", Quote(path) });
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            var process = Process.Start(info);
            try { CoreProcessLifetime.Attach(process); }
            catch
            {
                try { if (!process.HasExited) process.Kill(); }
                finally { process.Dispose(); }
                throw;
            }
            process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) { AppendLog(outputLog, args.Data); };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) { AppendLog(errorLog, args.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }

        private int RunCore(string[] arguments, bool hidden)
        {
            using (var process = Process.Start(CreateCoreStartInfo(arguments)))
            {
                process.WaitForExit();
                return process.ExitCode;
            }
        }

        private ProcessStartInfo CreateCoreStartInfo(string[] arguments)
        {
            return new ProcessStartInfo
            {
                FileName = core,
                Arguments = String.Join(" ", arguments),
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
        }

        private void AppendLog(string file, string line)
        {
            if (line == null) return;
            lock (logLock)
            {
                var upper = line.ToUpperInvariant();
                if (upper.Contains("CONNECTION DOWNLOAD CLOSED") ||
                    upper.Contains("CONNECTION UPLOAD CLOSED") ||
                    upper.Contains("FORCIBLY CLOSED BY THE REMOTE HOST") ||
                    upper.Contains("CONNECTION RESET BY PEER") ||
                    upper.Contains("USE OF CLOSED NETWORK CONNECTION") ||
                    upper.Contains("CONTEXT CANCELED") ||
                    upper.Contains("UNEXPECTED EOF"))
                    return;
                if (upper.Contains("ERROR") || upper.Contains("FATAL"))
                {
                    PrivateDiagnostics.Emit(
                        upper.Contains("OUTBOUND/DIRECT") ? "direct-warning" : "core-error",
                        line
                    );
                    return;
                }
                if (upper.Contains("WARN"))
                {
                    PrivateDiagnostics.Emit("core-warning", line);
                    return;
                }
                if (upper.Contains("URLTEST"))
                    PrivateDiagnostics.Emit("route-status", line);
            }
        }

#if !PROXY_ONLY
        private void PrepareZapretLog(string file)
        {
            try
            {
                Directory.CreateDirectory(runtime);
                File.WriteAllText(Path.Combine(runtime, file), "", new UTF8Encoding(false));
            }
            catch { }
        }

        private void AppendRawLog(string file, string line)
        {
            if (line == null) return;
            try
            {
                lock (logLock)
                {
                    var path = Path.Combine(runtime, file);
                    if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                        File.WriteAllText(path, "", new UTF8Encoding(false));
                    File.AppendAllText(
                        path,
                        DateTime.UtcNow.ToString("o") + " " + line + Environment.NewLine,
                        new UTF8Encoding(false)
                    );
                }
            }
            catch { }
            AppendLog(file, line);
        }

        private void HandleZapretExit(Process process)
        {
            var expected = System.Object.ReferenceEquals(process, expectedZapretExit);
            try
            {
                process.WaitForExit(2000);
                AppendRawLog(expected ? "zapret2.log" : "zapret2.error.log", "winws2 exited with code " + process.ExitCode + ".");
            }
            catch
            {
                if (!expected) AppendRawLog("zapret2.error.log", "winws2 exited; the exit code is unavailable.");
            }
            PrivateDiagnostics.Emit(
                expected ? "windows" : "core-error",
                expected ? "Zapret 2 core stopped" : "Zapret 2 core exited unexpectedly"
            );
            RaiseRunningStateChanged();
        }

#endif
        private void RaiseRunningStateChanged()
        {
            var handler = RunningStateChanged;
            if (handler != null) handler(this, EventArgs.Empty);
        }

        private Dictionary<string, object> LoadObject(string path)
        {
            return DeserializeObject(File.ReadAllText(path, Encoding.UTF8));
        }

        private Dictionary<string, object> DeserializeObject(string value)
        {
            return json.Deserialize<Dictionary<string, object>>(value);
        }

        private void SaveJson(string path, object value)
        {
            var content = json.Serialize(value);
            if (path == statePath) SaveSubscriptionCache(statePath + ".bak", content);
            SaveSubscriptionCache(path, content);
        }

        private static Dictionary<string, object> Object(params object[] values)
        {
            var result = new Dictionary<string, object>();
            for (var index = 0; index < values.Length; index += 2)
                result[Convert.ToString(values[index])] = values[index + 1];
            return result;
        }

        private static Dictionary<string, object> RemoteRuleSet(string tag, string path)
        {
            return Object(
                "type", "remote",
                "tag", tag,
                "format", "binary",
                "url", "https://fastly.jsdelivr.net/gh/runetfreedom/russia-v2ray-rules-dat@release/" + path,
                "update_interval", "6h"
            );
        }

        private static Dictionary<string, object> AsObject(object value)
        {
            return (Dictionary<string, object>)value;
        }

        private static ArrayList AsList(object value)
        {
            var list = value as ArrayList;
            if (list != null) return list;
            var collection = value as ICollection;
            if (collection != null) return new ArrayList(collection);
            throw new InvalidCastException("Expected a JSON array.");
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}
