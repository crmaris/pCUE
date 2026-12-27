using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace pCUE
{
    /// <summary>Outcome of an update check.</summary>
    public enum UpdateCheckState
    {
        /// <summary>Never checked in this session.</summary>
        Unknown,

        /// <summary>The installed copy is current.</summary>
        UpToDate,

        /// <summary>A newer build is published.</summary>
        UpdateAvailable,

        /// <summary>The check itself failed (offline, bad manifest, ...).</summary>
        Failed,
    }

    /// <summary>What a check found. Download fields are only set when an update is available.</summary>
    public sealed class AppUpdateInfo
    {
        public UpdateCheckState State { get; set; }
        public string InstalledVersion { get; set; }
        public string AvailableVersion { get; set; }
        public string DownloadUrl { get; set; }
        public string Sha256 { get; set; }
        public string Message { get; set; }

        public static AppUpdateInfo Failure(string installed, string message)
        {
            return new AppUpdateInfo
            {
                State = UpdateCheckState.Failed,
                InstalledVersion = installed,
                Message = message,
            };
        }
    }

    /// <summary>
    /// In-app updater for pCUE, mirroring the Powenetics V2/V3 component updater.
    ///
    /// It reads a JSON manifest over HTTPS and compares the published version with the version
    /// stamped into the running executable. Security rules, kept deliberately strict:
    ///   1. HTTPS only - plain HTTP is rejected for both the manifest and the download.
    ///   2. The manifest MUST supply a sha256; a download whose hash does not match is deleted.
    ///   3. Installation is coordinated by the caller and deferred while cooling is active.
    ///   4. Development/portable copies cannot silently replace a registered installation.
    ///
    /// TRUST: rules 1-2 are INTEGRITY, not authenticity. A compromised manifest repo serving a
    /// matching url+sha256 would be accepted with an empty signer pin, then launched elevated
    /// when the application is idle. A configured pin additionally requires valid Windows
    /// Authenticode trust and the verified signer's certificate thumbprint.
    ///
    /// Manifest shape (the shared Cybenetics manifest):
    ///   { "apps": { "pcue": { "version": "1.3.0.19", "url": "https://...", "sha256": "...",
    ///                         "notes": "..." } } }
    /// </summary>
    public sealed class AppUpdateService : IDisposable
    {
        public static bool AutomaticUpdateEligible(bool controllerPanelOpen, bool savedRecovery, bool acquisitionLeased, bool rpmHoldRunning, bool commanderConnected, bool remoteMode)
        {
            return !controllerPanelOpen && !savedRecovery && !acquisitionLeased && !rpmHoldRunning && !commanderConnected && !remoteMode;
        }
        public static bool IsInstalledCopy()
        {
            try
            {
                string running;
                using (var proc = Process.GetCurrentProcess())
                    running = Path.GetFullPath(proc.MainModule.FileName);
                const string keyName = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{FFD36531-9723-41F5-B7F1-EF00D5E83765}_is1";
                foreach (var view in new[] { Microsoft.Win32.RegistryView.Registry64, Microsoft.Win32.RegistryView.Registry32 })
                using (var root = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, view))
                using (var key = root.OpenSubKey(keyName))
                {
                    string location = key?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(location) && string.Equals(running, Path.GetFullPath(Path.Combine(location, "pCUE.exe")), StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch (Exception ex) { Debug.WriteLine("pCUE: installed-copy check failed: " + ex.Message); }
            return false;
        }
        public static void VerifyInstallerBeforeLaunch(string path, string expectedSha256)
        {
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
            {
                string actual = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "");
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The verified installer changed before launch.");
            }
        }
        /// <summary>
        /// Shared Cybenetics update manifest (public repo, so it is readable anonymously).
        /// Overridable via the Update_Manifest_Url setting.
        /// </summary>
        public const string DefaultManifestUrl =
            "https://raw.githubusercontent.com/crmaris/powenetics-updates/main/components.json";

        /// <summary>
        /// Optional Authenticode signer pin (certificate thumbprint, hex, case/space-insensitive).
        /// Empty (default) means integrity-only: HTTPS + sha256. When set, a verified download must
        /// ALSO carry an Authenticode signature from exactly this certificate, otherwise it is
        /// deleted and refused. Pin the release-signing cert here once one exists; until then leave
        /// empty — requiring a signature nobody produces would brick every update.
        /// </summary>
        public string ExpectedSignerThumbprint { get; set; } = "";

        /// <summary>This app's key inside the manifest's "apps" map.</summary>
        private const string ProductKey = "pcue";

        private readonly HttpClient _http;
        private bool _disposed;

        public AppUpdateService()
        {
            // .NET Framework honours the process-wide protocol list; make sure TLS 1.2 is on so
            // the request does not fail on machines still defaulting to TLS 1.0/1.1.
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }
            catch (Exception ex) { Debug.WriteLine("pCUE: could not enable TLS 1.2: " + ex.Message); }

            _http = new() { Timeout = TimeSpan.FromSeconds(30) };   // target-typed new (C# 9)
            // GitHub's raw endpoint wants a User-Agent.
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("pCUE-Updater");
        }

        /// <summary>Version of the running executable, e.g. "1.3.0.19" - the same value the title bar shows.</summary>
        public static string InstalledVersion
        {
            get
            {
                try
                {
                    string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    string v = FileVersionInfo.GetVersionInfo(exe).FileVersion;
                    return string.IsNullOrWhiteSpace(v) ? "unknown" : v.Trim();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("pCUE: could not read installed version: " + ex.Message);
                    return "unknown";
                }
            }
        }

        // ---------------------------------------------------------------- check

        /// <summary>
        /// Fetches the manifest and decides whether an update is available. Never throws for the
        /// ordinary failure modes (offline, bad JSON) - those come back as State.Failed.
        /// </summary>
        public async Task<AppUpdateInfo> CheckAsync(string manifestUrl,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            string installed = InstalledVersion;

            if (string.IsNullOrWhiteSpace(manifestUrl)) manifestUrl = DefaultManifestUrl;
            if (!IsHttps(manifestUrl))
                return AppUpdateInfo.Failure(installed, "Manifest URL must use HTTPS.");

            const int MaxManifestBytes = 1024 * 1024;
            try
            {
                using (HttpResponseMessage response = await _http
                           .GetAsync(manifestUrl, HttpCompletionOption.ResponseHeadersRead,
                                     cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    Uri finalUri = response.RequestMessage?.RequestUri;
                    if (finalUri != null && finalUri.Scheme != Uri.UriSchemeHttps)
                        return AppUpdateInfo.Failure(installed, "Manifest redirect must use HTTPS.");
                    if (response.Content.Headers.ContentLength.HasValue &&
                        response.Content.Headers.ContentLength.Value > MaxManifestBytes)
                        return AppUpdateInfo.Failure(installed, "Update manifest is too large.");
                    using (Stream src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var ms = new MemoryStream())
                    {
                        var buffer = new byte[16384];
                        int read;
                        while ((read = await src.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            if (ms.Length + read > MaxManifestBytes)
                                return AppUpdateInfo.Failure(installed, "Update manifest is too large.");
                            ms.Write(buffer, 0, read);
                        }
                        string json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                        return BuildFromManifest(json, installed);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return AppUpdateInfo.Failure(installed, "Could not read the update manifest: " + ex.Message);
            }
        }

        /// <summary>Turns the manifest into an update decision, rejecting incomplete entries.</summary>
        private static AppUpdateInfo BuildFromManifest(string json, string installed)
        {
            Dictionary<string, object> entry = null;
            try
            {
                var serializer = new JavaScriptSerializer();
                var root = serializer.DeserializeObject(json) as Dictionary<string, object>;
                object appsObj;
                if (root != null && root.TryGetValue("apps", out appsObj))
                {
                    var apps = appsObj as Dictionary<string, object>;
                    object mine;
                    if (apps != null && apps.TryGetValue(ProductKey, out mine))
                        entry = mine as Dictionary<string, object>;
                }
            }
            catch (Exception ex)
            {
                return AppUpdateInfo.Failure(installed, "Update manifest could not be parsed: " + ex.Message);
            }

            if (entry == null)
            {
                return AppUpdateInfo.Failure(installed,
                    "The update manifest has no entry for pCUE yet.");
            }

            string version = GetString(entry, "version");
            string url = GetString(entry, "url");
            string sha256 = GetString(entry, "sha256");
            string notes = GetString(entry, "notes");

            if (string.IsNullOrWhiteSpace(version))
                return AppUpdateInfo.Failure(installed, "The manifest entry for pCUE has no version.");

            if (!IsRemoteNewer(installed, version))
            {
                return new AppUpdateInfo
                {
                    State = UpdateCheckState.UpToDate,
                    InstalledVersion = installed,
                    AvailableVersion = version,
                    Message = "pCUE " + installed + " is current.",
                };
            }

            // A newer version is advertised, but we will not fetch it without an integrity anchor.
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(sha256))
            {
                return AppUpdateInfo.Failure(installed,
                    "pCUE " + version + " is listed but its manifest entry is missing a url or " +
                    "sha256, so it cannot be verified. Not downloading.");
            }

            if (!IsHttps(url))
                return AppUpdateInfo.Failure(installed, "The download URL must use HTTPS.");

            string headline = "pCUE " + version + " is available (installed " + installed + ").";

            return new AppUpdateInfo
            {
                State = UpdateCheckState.UpdateAvailable,
                InstalledVersion = installed,
                AvailableVersion = version,
                DownloadUrl = url,
                Sha256 = sha256,
                Message = string.IsNullOrWhiteSpace(notes) ? headline : headline + " " + notes,
            };
        }

        // ---------------------------------------------------------------- download

        /// <summary>
        /// Downloads the installer and verifies its SHA-256. Returns the verified path on disk -
        /// it is NOT executed here. The caller must confirm with the user before launching it.
        /// Returns null (with a message) if anything fails; a mismatched file is deleted.
        /// Downloads are capped at 64 MB; cancelled/oversized/failed downloads are deleted so no
        /// partial file is left behind.
        /// </summary>
        public async Task<string> DownloadVerifiedInstallerAsync(AppUpdateInfo info,
            IProgress<string> progress = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (info == null) throw new ArgumentNullException("info");
            if (info.State != UpdateCheckState.UpdateAvailable)
                throw new InvalidOperationException("No update is available to download.");
            if (!IsHttps(info.DownloadUrl))
                throw new InvalidOperationException("The download URL must use HTTPS.");
            if (string.IsNullOrWhiteSpace(info.Sha256))
                throw new InvalidOperationException("Refusing to download without an expected SHA-256.");

            const long MaxInstallerBytes = 64L * 1024 * 1024;

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "pCUE", "updates");
            Directory.CreateDirectory(dir);

            string fileName;
            try { fileName = Path.GetFileName(new Uri(info.DownloadUrl).LocalPath); }
            catch { fileName = null; }
            // Sanitize: URL filenames are attacker-influenced; keep only the leaf name.
            try { fileName = Path.GetFileName(fileName ?? ""); } catch { fileName = ""; }
            if (string.IsNullOrWhiteSpace(fileName)) fileName = "pCUE_setup.exe";
            if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) fileName = "pCUE_setup.exe";
            string target = Path.Combine(dir, fileName);
            string tempTarget = target + "." + Guid.NewGuid().ToString("N") + ".tmp";

            if (progress != null) progress.Report("Downloading " + fileName + "...");

            try
            {
                using (HttpResponseMessage response = await _http
                           .GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead,
                                     cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    Uri finalUri = response.RequestMessage?.RequestUri;
                    if (finalUri != null && finalUri.Scheme != Uri.UriSchemeHttps)
                        throw new InvalidOperationException("Update download redirect must use HTTPS.");
                    if (response.Content.Headers.ContentLength.HasValue &&
                        response.Content.Headers.ContentLength.Value > MaxInstallerBytes)
                        throw new InvalidOperationException("Update installer too large; refusing download.");
                    using (Stream src = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var dst = new FileStream(tempTarget, FileMode.CreateNew, FileAccess.Write,
                                                    FileShare.None, 81920, true))
                    {
                        var buffer = new byte[81920];
                        long total = 0;
                        int read;
                        while ((read = await src.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            total += read;
                            if (total > MaxInstallerBytes)
                                throw new InvalidOperationException("Update installer too large; refusing download.");
                            await dst.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }

                if (progress != null) progress.Report("Verifying checksum...");

                string actual = ComputeSha256(tempTarget);
                if (!actual.Equals(info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "Checksum mismatch - the download was rejected and deleted. Expected " +
                        info.Sha256.Trim() + ", got " + actual + ".");
                }

                string pin = (ExpectedSignerThumbprint ?? "").Replace(" ", "").Trim();
                if (pin.Length > 0)
                {
                    if (progress != null) progress.Report("Verifying signature...");
                    string signer = GetAuthenticodeThumbprint(tempTarget);
                    if (signer == null)
                    {
                        throw new InvalidOperationException(
                            "The download has no valid trusted Authenticode signature but a signer pin is configured - rejected and deleted.");
                    }
                    if (!signer.Equals(pin, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "Signer mismatch - the download was rejected and deleted. Expected " +
                            pin + ", got " + signer + ".");
                    }
                }

                // Publish at the final filename only after checksum and optional signer checks pass.
                if (File.Exists(target)) File.Replace(tempTarget, target, null);
                else File.Move(tempTarget, target);
            }
            catch
            {
                TryDelete(tempTarget);
                throw;
            }

            if (progress != null) progress.Report("Verified.");
            return target;
        }

        // ---------------------------------------------------------------- helpers

        private static string GetString(Dictionary<string, object> map, string key)
        {
            object value;
            if (map != null && map.TryGetValue(key, out value) && value != null)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            return null;
        }

        private static bool IsHttps(string url)
        {
            Uri uri;
            return !string.IsNullOrWhiteSpace(url)
                && Uri.TryCreate(url, UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttps;
        }

        /// <summary>
        /// True when <paramref name="remote"/> is a strictly newer version than
        /// <paramref name="installed"/>. Both are dotted numeric versions (e.g. "1.3.0.19").
        /// If either cannot be parsed we report "not newer" - never nag on a version we do not
        /// understand, and never offer a download we cannot justify.
        /// </summary>
        private static bool IsRemoteNewer(string installed, string remote)
        {
            Version a, b;
            if (!TryParseVersion(installed, out a)) return false;
            if (!TryParseVersion(remote, out b)) return false;
            return b > a;
        }

        private static bool TryParseVersion(string text, out Version version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text)) return false;
            text = text.Trim();
            // Version.TryParse needs at least major.minor; accept a bare "5" too.
            if (!text.Contains(".")) text += ".0";
            return Version.TryParse(text, out version);
        }

        private static string ComputeSha256(string path)
        {
            using var sha = SHA256.Create();          // using declarations (C# 8)
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }

        /// <summary>
        /// Thumbprint of the embedded signer that Windows actually verified, or null for
        /// unsigned, modified, untrusted, catalog-only or unreadable files. Uses cached Windows trust
        /// only, without UI or network retrieval. A manifest hash is not signer authentication.
        /// </summary>
        public static string GetAuthenticodeThumbprint(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return null;
                var file = new WinTrustFile { Size = (uint)Marshal.SizeOf(typeof(WinTrustFile)), Path = System.IO.Path.GetFullPath(path) };
                IntPtr filePointer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WinTrustFile)));
                bool initialized = false;
                var data = new WinTrustData { Size = (uint)Marshal.SizeOf(typeof(WinTrustData)), UiChoice = 2, UnionChoice = 1,
                    File = filePointer, StateAction = 1, ProviderFlags = 0x1000 | 0x10, UiContext = 1 };
                var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
                try
                {
                    Marshal.StructureToPtr(file, filePointer, false); initialized = true;
                    if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return null;
                    IntPtr provider = WTHelperProvDataFromStateData(data.StateData);
                    if (provider == IntPtr.Zero) return null;
                    IntPtr signerPointer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                    if (signerPointer == IntPtr.Zero) return null;
                    var signer = (ProviderSignerHeader)Marshal.PtrToStructure(signerPointer, typeof(ProviderSignerHeader));
                    if (signer.CertificateCount == 0 || signer.Certificates == IntPtr.Zero) return null;
                    var certificate = (ProviderCertificateHeader)Marshal.PtrToStructure(signer.Certificates, typeof(ProviderCertificateHeader));
                    if (certificate.Certificate == IntPtr.Zero) return null;
                    using (var cert = new X509Certificate2(certificate.Certificate)) return cert.GetCertHashString();
                }
                finally
                {
                    try { if (initialized) { data.StateAction = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref data); } }
                    finally { if (initialized) Marshal.DestroyStructure(filePointer, typeof(WinTrustFile)); Marshal.FreeHGlobal(filePointer); }
                }
            }
            catch
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WinTrustFile
        {
            public uint Size;
            [MarshalAs(UnmanagedType.LPWStr)] public string Path;
            public IntPtr FileHandle, KnownSubject;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct WinTrustData
        {
            public uint Size;
            public IntPtr PolicyCallback, SipClient;
            public uint UiChoice, RevocationChecks, UnionChoice;
            public IntPtr File;
            public uint StateAction;
            public IntPtr StateData, UrlReference;
            public uint ProviderFlags, UiContext;
            public IntPtr SignatureSettings;
        }
        // Read only the leading fields of the provider-owned native structures.
        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderSignerHeader
        {
            public uint Size, VerifyTimeLow, VerifyTimeHigh, CertificateCount;
            public IntPtr Certificates;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderCertificateHeader
        {
            public uint Size;
            public IntPtr Certificate;
        }
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);
        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Debug.WriteLine("pCUE: could not delete rejected download: " + ex.Message); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _http.Dispose(); }
            catch (Exception ex) { Debug.WriteLine("pCUE: update HttpClient dispose failed: " + ex.Message); }
        }
    }
}
