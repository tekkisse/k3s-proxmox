using System.Diagnostics;
using K3sProxmox.Web.Options;
using K3sProxmox.Web.Services.Provisioning;

namespace K3sProxmox.Tests;

/// <summary>Runs `bash -n` over every generated script to catch quoting/heredoc mistakes.</summary>
public class ScriptSyntaxTests
{
    private static readonly ClusterInstallContext Ctx = new("team-dev", "team-dev.k8s.example.com", "v1.33.5+k3s1",
        "tok", "10.20.0.100", "10.20.0.200", "1.18.3", "9.1.0", "https://example.com/get-helm");

    private static readonly CephOptions Ceph = new()
    {
        Enabled = true,
        ClusterId = "0a1b2c3d-1111-2222-3333-444455556666",
        Monitors = ["10.20.1.11:6789", "10.20.1.12:6789", "10.20.1.13:6789"],
        UserKey = "AQBexample==",
    };

    private static readonly CephOptions CephNs = new()
    {
        Enabled = true,
        ClusterId = Ceph.ClusterId,
        Monitors = Ceph.Monitors,
        UserKey = Ceph.UserKey,
        RadosNamespace = "team",
    };

    public static TheoryData<string> Scripts() => new()
    {
        "prepare", "server0", "server1", "agent", "helm", "cilium", "wait", "argocd", "apply", "drain", "list", "forget",
        "prepare-ceph", "prepare-ceph-aes256k", "server0-ceph", "ceph", "ceph-ns", "release",
    };

    [Fact]
    public void Ceph_disables_local_storage_and_builds_valid_csi_config()
    {
        Assert.DoesNotContain("local-storage", K3sScripts.InstallFirstServer(Ctx, "n0", "10.20.0.100"));
        Assert.Contains("  - local-storage", K3sScripts.InstallFirstServer(Ctx with { DisableLocalStorage = true }, "n0", "10.20.0.100"));

        var s = K3sScripts.InstallCephCsi(CephNs, "team-dev", 2);
        Assert.Contains("""
              - clusterID: "0a1b2c3d-1111-2222-3333-444455556666"
                monitors:
                  - "10.20.1.11:6789"
                  - "10.20.1.12:6789"
                  - "10.20.1.13:6789"
                rbd:
                  radosNamespace: "team"
            provisioner:
              replicaCount: 2
            """.Replace("\r\n", "\n"), s.Replace("\r\n", "\n"));
        Assert.Contains("storageclass.kubernetes.io/is-default-class: \"true\"", s);
        Assert.Contains("volumeNamePrefix: \"team-dev-\"", s);
    }

    [Fact]
    public void Ceph_user_key_is_cleaned_and_validated()
    {
        // Real cephx layout: type 1 (AES), created sec+nsec, secret length 16, 16-byte secret => 40 base64 chars.
        var raw = new byte[28];
        raw[0] = 1;
        raw[10] = 16;
        for (var i = 12; i < 28; i++) raw[i] = (byte)i;
        var key = Convert.ToBase64String(raw);
        Assert.Equal(40, key.Length);

        var ok = new CephOptions { UserKey = $"\"{key}\"\r\n " };
        Assert.Equal(key, ok.CleanUserKey);
        Assert.Null(ok.UserKeyProblem());
        Assert.Contains($"userKey: \"{key}\"", K3sScripts.InstallCephCsi(new CephOptions
        {
            ClusterId = "c", Monitors = ["m:6789"], UserKey = key + "\r",
        }, "x", 1));

        Assert.NotNull(new CephOptions { UserKey = "key = " + key }.UserKeyProblem());
        Assert.False(ok.RequiresAes256kKernel);
        // aes256k key (type 2, 32-byte secret) as created by newer Ceph releases: valid, but nodes need Linux 7.0+.
        var raw2 = new byte[44];
        raw2[0] = 2;
        raw2[10] = 32;
        var aes256k = new CephOptions { UserKey = Convert.ToBase64String(raw2) };
        Assert.Equal(60, aes256k.CleanUserKey.Length);
        Assert.Null(aes256k.UserKeyProblem());
        Assert.True(aes256k.RequiresAes256kKernel);
        Assert.Contains("needs Linux 7.0", K3sScripts.PrepareNode(ceph: true, aes256kKey: true));
        Assert.DoesNotContain("needs Linux 7.0", K3sScripts.PrepareNode(ceph: true));
        Assert.NotNull(new CephOptions { UserKey = "AQBexample==" }.UserKeyProblem());
        Assert.NotNull(new CephOptions { UserKey = "" }.UserKeyProblem());
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Script_is_valid_bash(string name)
    {
        var script = name switch
        {
            "prepare" => K3sScripts.PrepareNode(),
            "server0" => K3sScripts.InstallFirstServer(Ctx, "n0", "10.20.0.100"),
            "server1" => K3sScripts.InstallAdditionalServer(Ctx, "n1", "10.20.0.101"),
            "agent" => K3sScripts.InstallAgent(Ctx, "a0", "10.20.0.102"),
            "helm" => K3sScripts.InstallHelm(Ctx),
            "cilium" => K3sScripts.InstallCilium(Ctx),
            "wait" => K3sScripts.WaitForNodesReady(["n0", "a0"]),
            "argocd" => K3sScripts.InstallArgoCd(Ctx, "$2a$10$abcdefghijklmnopqrstuuABCDEFGHIJKLMNOPQRSTUVWXYZ01234"),
            "apply" => K3sScripts.ApplyManifest(ArgoManifests.Build(Ctx,
                new GitSource("https://git.example.com/a.git", "main", ".", "u", "p"),
                [new StandardAppOptions { Key = "x", RepoUrl = "https://c.example.com", Chart = "x", HelmValues = "a: 1\n" }])),
            "drain" => K3sScripts.DrainAndDeleteNode("a0"),
            "list" => K3sScripts.ListNodes(),
            "forget" => K3sScripts.ForgetNode("a0"),
            "prepare-ceph" => K3sScripts.PrepareNode(ceph: true),
            "prepare-ceph-aes256k" => K3sScripts.PrepareNode(ceph: true, aes256kKey: true),
            "server0-ceph" => K3sScripts.InstallFirstServer(Ctx with { DisableLocalStorage = true }, "n0", "10.20.0.100"),
            "ceph" => K3sScripts.InstallCephCsi(Ceph, "team-dev", 2),
            "ceph-ns" => K3sScripts.InstallCephCsi(CephNs, "c", 1),
            "release" => K3sScripts.ReleaseVolumes(),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        };

        var bash = FindBash();
        if (bash is null) return; // bash not available on this machine

        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, script.Replace("\r\n", "\n"));
            var psi = new ProcessStartInfo(bash, ["-n", file]) { RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, $"bash -n failed for {name}: {err}\n{script}");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string? FindBash()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? [@"C:\Program Files\Git\bin\bash.exe", @"C:\Program Files\Git\usr\bin\bash.exe"]
            : ["/bin/bash", "/usr/bin/bash"];
        return candidates.FirstOrDefault(File.Exists);
    }
}
