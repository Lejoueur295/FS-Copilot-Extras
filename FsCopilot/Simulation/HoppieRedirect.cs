namespace FsCopilot.Simulation;

using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

// Sends this PC's own Hoppie traffic to FS Copilot (idea and names: Hurfi, fs-copilot-hoppie): a marked block in
// Windows' hosts file, and a certificate only this Windows user trusts, for hoppie.nl alone. The hosts file needs
// administrator rights, so a second, elevated FS Copilot without a window does it: one Windows question per run.
internal sealed class HoppieRedirect : IDisposable
{
    public const string Host = "www.hoppie.nl", Alias = "hoppie.nl";
    private const string Begin = "# FS Copilot Hoppie Capture BEGIN", End = "# FS Copilot Hoppie Capture END";
    private const string CertName = "FS Copilot Hoppie (this PC only)";
    private const string Argument = "--hoppie-hosts";

    private readonly string _name = $"Local\\FSCopilot-Hoppie-{Guid.NewGuid():N}";
    private readonly EventWaitHandle _on;
    private Process? _helper;

    public HoppieRedirect() => _on = new EventWaitHandle(false, EventResetMode.ManualReset, _name);

    private static string HostsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public static bool Installed
    {
        get
        {
            try { return File.ReadAllText(HostsPath, Encoding.Latin1).Contains(Begin, StringComparison.Ordinal); }
            catch { return false; }
        }
    }

    public bool HelperRuns => _helper is { HasExited: false };

    // Asks Windows for administrator rights when the helper isn't running. False: the pilot said no.
    public bool StartHelper()
    {
        if (HelperRuns) return true;
        try
        {
            _helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"{Argument} {Environment.ProcessId} {_name}")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return _helper != null;
        }
        catch (Win32Exception) { return false; }
    }

    public void Set(bool on)
    {
        if (on) _on.Set(); else _on.Reset();
    }

    public void Dispose()
    {
        _on.Reset();   // the helper also stops by itself once this process is gone
        _on.Dispose();
    }

    // The elevated helper: true when these arguments were for it. It only ever writes its own block.
    public static bool RunHelper(string[] args)
    {
        if (args.Length < 1 || args[0] != Argument) return false;
        if (args.Length < 3 || !int.TryParse(args[1], out var pid)) { Environment.ExitCode = 2; return true; }
        try
        {
            using var on = EventWaitHandle.OpenExisting(args[2]);
            using var parent = Process.GetProcessById(pid);
            var now = false;
            Write(false);   // left by a crash
            while (!parent.WaitForExit(500))
            {
                var want = on.WaitOne(0);
                if (want == now) continue;
                Write(want);
                now = want;
            }
        }
        catch { Environment.ExitCode = 1; }
        finally { try { Write(false); } catch { Environment.ExitCode = 1; } }
        return true;
    }

    private static void Write(bool on)
    {
        // Latin1 keeps every other byte of the file as it's.
        var old = File.Exists(HostsPath) ? File.ReadAllText(HostsPath, Encoding.Latin1) : "";
        var text = Edit(old, on);
        if (text == old) return;
        File.WriteAllText(HostsPath, text, Encoding.Latin1);
        try { DnsFlushResolverCache(); } catch { /* Windows notices the file by itself too */ }
    }

    internal static string Edit(string hosts, bool on)
    {
        for (var a = hosts.IndexOf(Begin, StringComparison.Ordinal); a >= 0; a = hosts.IndexOf(Begin, StringComparison.Ordinal))
        {
            var b = hosts.IndexOf(End, a, StringComparison.Ordinal);
            if (b < 0) break;   // damaged by hand: not ours to guess what follows
            b += End.Length;
            if (b < hosts.Length && hosts[b] == '\r') b++;
            if (b < hosts.Length && hosts[b] == '\n') b++;
            hosts = hosts.Remove(a, b - a);
        }
        if (!on) return hosts;
        if (hosts.Length > 0 && !hosts.EndsWith('\n')) hosts += "\r\n";
        return hosts + $"{Begin}\r\n127.0.0.1 {Host}\r\n::1 {Host}\r\n127.0.0.1 {Alias}\r\n::1 {Alias}\r\n{End}\r\n";
    }

    [DllImport("dnsapi.dll")] private static extern bool DnsFlushResolverCache();

    // ---- certificate -----------------------------------------------------------------------------

    internal static X509Certificate2 MakeCertificate(X509KeyStorageFlags flags)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={CertName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        san.AddDnsName(Alias);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));   // can't sign other certificates
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));   // server only
        using var made = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(2));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null, flags);
    }

    // From this user's store, its key not exportable, made and trusted the first time (Windows asks once).
    public static X509Certificate2 Certificate()
    {
        using var mine = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        mine.Open(OpenFlags.ReadWrite);
        var cert = mine.Certificates.FirstOrDefault(c => c.Subject == $"CN={CertName}" && c.HasPrivateKey && c.NotAfter > DateTime.Now.AddDays(30));
        if (cert == null)
        {
            cert = MakeCertificate(X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
            mine.Add(cert);
        }
        using var root = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        root.Open(OpenFlags.ReadWrite);
        if (root.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).Count == 0)
        {
            using var pub = X509CertificateLoader.LoadCertificate(cert.Export(X509ContentType.Cert));
            root.Add(pub);
        }
        return cert;
    }

    // Switched off: the certificate goes too (Windows asks once).
    public static void Forget()
    {
        foreach (var name in new[] { StoreName.Root, StoreName.My })
            try
            {
                using var store = new X509Store(name, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                foreach (var c in store.Certificates.Where(c => c.Subject == $"CN={CertName}").ToList()) store.Remove(c);
            }
            catch (Exception e) { Log.Information("[Hoppie] Certificate left in place: {Reason}", e.Message); }
    }
}
