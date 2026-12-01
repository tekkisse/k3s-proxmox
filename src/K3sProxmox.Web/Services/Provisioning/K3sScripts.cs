using System.Text;
using K3sProxmox.Web.Options;

namespace K3sProxmox.Web.Services.Provisioning;

/// <summary>Everything the installer scripts need to know about the cluster.</summary>
public record ClusterInstallContext(
    string ClusterName,
    string Fqdn,
    string K3sVersion,
    string Token,
    string FirstServerIp,
    string IngressIp,
    string CiliumVersion,
    string ArgoCdChartVersion,
    string HelmInstallScriptUrl,
    bool DisableLocalStorage = false)
{
    public string ApiHost => $"api.{Fqdn}";
    public string ArgoCdHost => $"argocd.{Fqdn}";
}

/// <summary>
/// Bash scripts executed (as root) on the VMs. Each script is safe to run again, so failed
/// operations can be retried.
/// </summary>
public static class K3sScripts
{
    private const string Kubeconfig = "export KUBECONFIG=/etc/rancher/k3s/k3s.yaml\nexport PATH=$PATH:/usr/local/bin\n";

    /// <param name="ceph">Load the rbd module and check the CPU for ceph-csi.</param>
    /// <param name="aes256kKey">The Ceph key is aes256k: the kernel client needs Linux 7.0+ to use it.</param>
    public static string PrepareNode(bool ceph = false, bool aes256kKey = false) =>
        PrepareNodeBase + (ceph ? "\n" + LoadRbdModule : "") + (ceph && aes256kKey ? RequireAes256kKernel : "");

    private const string RequireAes256kKernel = """
        kver=$(uname -r); kmaj=${kver%%.*}
        if [ "$kmaj" -lt 7 ] 2>/dev/null; then
          {
            echo "Kernel $kver on $(hostname) cannot mount Ceph volumes with an aes256k key (needs Linux 7.0 or newer)."
            echo "Build the VM template from an image with a 7.0+ kernel (e.g. Ubuntu 26.04), see README \"Ceph storage\"."
          } >&2
          exit 1
        fi
        echo "kernel $kver supports aes256k Ceph keys"

        """;

    /// <summary>ceph-csi maps RBD images with the kernel client; the module may live in linux-modules-extra.</summary>
    private const string LoadRbdModule = """
        # The ceph-csi image is built for x86-64-v3; on older vCPU types it dies with "CPU does not support x86-64-v3".
        if ld=$(ls /lib64/ld-linux-x86-64.so.2 2>/dev/null) && "$ld" --help 2>/dev/null | grep -q 'x86-64-v3'; then
          if ! "$ld" --help | grep -q 'x86-64-v3 (supported'; then
            {
              echo "This VM's CPU does not support x86-64-v3, which the ceph-csi image requires."
              echo "Set PROXMOX_CPU_TYPE=x86-64-v3 (or host) in .env, rebuild the app and recreate the cluster."
              echo "CPU: $(grep -m1 'model name' /proc/cpuinfo)"
            } >&2
            exit 1
          fi
        fi
        if ! modprobe rbd 2>/dev/null; then
          apt-get update -qq
          DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "linux-modules-extra-$(uname -r)"
          modprobe rbd
        fi
        echo rbd > /etc/modules-load.d/rbd.conf
        echo "rbd kernel module loaded"

        """;

    private const string PrepareNodeBase = """
        # Wait for cloud-init to finish (package installs, user creation, growpart)
        cloud-init status --wait >/dev/null 2>&1 || true
        # Container AppArmor profile. containerd generates cri-containerd.apparmor.d only if no profile of that name is
        # loaded, so pre-load its default (containerd 2.1 contrib/apparmor) plus rules for the stacked label
        # "cri-containerd.apparmor.d//&unconfined" that AppArmor 5 (Ubuntu 26.04) gives some container processes.
        # Without them processes in one container can't signal each other (PostgreSQL loops on
        # "could not signal for checkpoint: Permission denied").
        if [ "$(cat /sys/module/apparmor/parameters/enabled 2>/dev/null)" = "Y" ] && command -v apparmor_parser >/dev/null; then
          cat > /etc/apparmor.d/cri-containerd.apparmor.d <<'__AA_EOF__'
        include if exists <tunables/global>

        profile cri-containerd.apparmor.d flags=(attach_disconnected,mediate_deleted) {
          include if exists <abstractions/base>

          network,
          capability,
          file,
          umount,
          signal (receive) peer=unconfined,
          signal (receive) peer=runc,
          signal (receive) peer=crun,
          signal (send,receive) peer=cri-containerd.apparmor.d,
          signal (send,receive) peer="cri-containerd.apparmor.d//&unconfined",

          deny @{PROC}/* w,
          deny @{PROC}/{[^1-9],[^1-9][^0-9],[^1-9s][^0-9y][^0-9s],[^1-9][^0-9][^0-9][^0-9]*}/** w,
          deny @{PROC}/sys/[^k]** w,
          deny @{PROC}/sys/kernel/{?,??,[^s][^h][^m]**} w,
          deny @{PROC}/sysrq-trigger rwklx,
          deny @{PROC}/mem rwklx,
          deny @{PROC}/kmem rwklx,
          deny @{PROC}/kcore rwklx,

          deny mount,

          deny /sys/[^f]*/** wklx,
          deny /sys/f[^s]*/** wklx,
          deny /sys/fs/[^c]*/** wklx,
          deny /sys/fs/c[^g]*/** wklx,
          deny /sys/fs/cg[^r]*/** wklx,
          deny /sys/firmware/** rwklx,
          deny /sys/devices/virtual/powercap/** rwklx,
          deny /sys/kernel/security/** rwklx,

          ptrace (trace,tracedby,read,readby) peer=cri-containerd.apparmor.d,
          ptrace (trace,tracedby,read,readby) peer="cri-containerd.apparmor.d//&unconfined",
        }
        __AA_EOF__
          if apparmor_parser -r -W /etc/apparmor.d/cri-containerd.apparmor.d 2>/tmp/aa.err; then
            echo "container AppArmor profile loaded"
          else
            echo "WARNING: could not load container AppArmor profile, containerd will use its own: $(cat /tmp/aa.err)"
            rm -f /etc/apparmor.d/cri-containerd.apparmor.d
          fi
        fi
        swapoff -a || true
        sed -i '/\sswap\s/s/^/#/' /etc/fstab || true
        systemctl disable --now ufw >/dev/null 2>&1 || true
        # Cilium/eBPF friendly sysctls
        cat > /etc/sysctl.d/90-k3s.conf <<'EOF'
        net.ipv4.ip_forward = 1
        fs.inotify.max_user_instances = 1024
        fs.inotify.max_user_watches = 1048576
        EOF
        sysctl --system >/dev/null
        # Fail early, with a useful message, if the node can't resolve public names (k3s/helm/images need it)
        for i in $(seq 1 30); do getent hosts get.k3s.io >/dev/null && break; sleep 2; done
        if ! getent hosts get.k3s.io >/dev/null; then
          {
            echo "DNS resolution is not working on $(hostname): cannot resolve get.k3s.io"
            echo "--- resolvers (check NETWORK_DNS_SERVER_* in .env) ---"
            resolvectl dns 2>/dev/null || cat /etc/resolv.conf
            echo "--- default route ---"
            ip route show default
          } >&2
          exit 1
        fi
        command -v curl >/dev/null || (apt-get update -qq && apt-get install -y -qq curl)
        # Guest agent: lets Proxmox show node IPs and run `qm guest exec` for troubleshooting. Optional.
        # Fresh cloud images run unattended-upgrades on first boot, so wait for the dpkg lock instead of failing.
        if ! command -v qemu-ga >/dev/null; then
          if ! out=$(apt-get -o DPkg::Lock::Timeout=300 update -qq 2>&1 \
               && DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=300 install -y -qq qemu-guest-agent 2>&1); then
            echo "Could not install qemu-guest-agent (continuing):"; echo "$out" | tail -n 5
          fi
        fi
        if command -v qemu-ga >/dev/null; then
          systemctl enable --now qemu-guest-agent >/dev/null 2>&1 || true
          systemctl is-active --quiet qemu-guest-agent && echo "qemu-guest-agent running" \
            || echo "qemu-guest-agent installed but not running: $(systemctl status qemu-guest-agent --no-pager 2>&1 | tail -n 3)"
        fi
        echo "node prepared: $(hostname)"
        """;

    /// <summary>First control-plane node: initialises embedded etcd, no flannel/kube-proxy (Cilium replaces them).</summary>
    public static string InstallFirstServer(ClusterInstallContext c, string nodeName, string nodeIp) =>
        InstallServer(c, nodeName, nodeIp, joinExisting: false);

    public static string InstallAdditionalServer(ClusterInstallContext c, string nodeName, string nodeIp) =>
        InstallServer(c, nodeName, nodeIp, joinExisting: true);

    private static string InstallServer(ClusterInstallContext c, string nodeName, string nodeIp, bool joinExisting)
    {
        var sb = new StringBuilder();
        sb.AppendLine("mkdir -p /etc/rancher/k3s");
        sb.AppendLine("umask 077");
        sb.AppendLine("cat > /etc/rancher/k3s/config.yaml <<'EOF'");
        if (joinExisting) sb.AppendLine($"server: \"https://{c.FirstServerIp}:6443\"");
        else sb.AppendLine("cluster-init: true");
        sb.AppendLine($"token: \"{c.Token}\"");
        sb.AppendLine($"node-name: \"{nodeName}\"");
        sb.AppendLine($"node-ip: \"{nodeIp}\"");
        sb.AppendLine("tls-san:");
        sb.AppendLine($"  - \"{c.ApiHost}\"");
        sb.AppendLine($"  - \"{nodeIp}\"");
        sb.AppendLine($"  - \"{c.FirstServerIp}\"");
        sb.AppendLine("flannel-backend: none");
        sb.AppendLine("disable-network-policy: true");
        sb.AppendLine("disable-kube-proxy: true");
        sb.AppendLine("disable:");
        sb.AppendLine("  - traefik");
        sb.AppendLine("  - servicelb");
        // k3s re-applies its local-path StorageClass (marked default) on every start, so with Ceph as the
        // default class the bundled provisioner is disabled rather than just un-defaulted.
        if (c.DisableLocalStorage) sb.AppendLine("  - local-storage");
        sb.AppendLine("write-kubeconfig-mode: \"0600\"");
        sb.AppendLine("EOF");
        sb.AppendLine($"curl -sSfL --retry 5 --retry-delay 3 --retry-all-errors https://get.k3s.io | INSTALL_K3S_VERSION='{c.K3sVersion}' sh -s - server");
        sb.Append(Kubeconfig);
        sb.AppendLine("for i in $(seq 1 120); do kubectl get --raw=/readyz >/dev/null 2>&1 && break; sleep 5; done");
        sb.AppendLine("kubectl get --raw=/readyz");
        sb.AppendLine("echo; echo \"k3s server running on $(hostname)\"");
        return sb.ToString();
    }

    public static string InstallAgent(ClusterInstallContext c, string nodeName, string nodeIp)
    {
        var sb = new StringBuilder();
        sb.AppendLine("mkdir -p /etc/rancher/k3s");
        sb.AppendLine("umask 077");
        sb.AppendLine("cat > /etc/rancher/k3s/config.yaml <<'EOF'");
        sb.AppendLine($"server: \"https://{c.FirstServerIp}:6443\"");
        sb.AppendLine($"token: \"{c.Token}\"");
        sb.AppendLine($"node-name: \"{nodeName}\"");
        sb.AppendLine($"node-ip: \"{nodeIp}\"");
        sb.AppendLine("EOF");
        // Install without starting: `systemctl start` on a k3s agent blocks until it has registered with the
        // server, which hangs indefinitely when registration keeps failing. Start it asynchronously and wait
        // with a bounded timeout, printing the agent's own log on failure so the reason is visible.
        sb.AppendLine($"curl -sSfL --retry 5 --retry-delay 3 --retry-all-errors https://get.k3s.io | INSTALL_K3S_VERSION='{c.K3sVersion}' INSTALL_K3S_SKIP_START=true sh -s - agent");
        sb.AppendLine("systemctl enable k3s-agent >/dev/null 2>&1");
        sb.AppendLine("systemctl restart --no-block k3s-agent");
        sb.Append($$"""
            for i in $(seq 1 {{AgentStartTimeoutSeconds / 5}}); do
              [ "$(systemctl is-active k3s-agent || true)" = active ] && break
              sleep 5
            done
            state=$(systemctl is-active k3s-agent || true)
            if [ "$state" != active ]; then
              {
                echo "--- last k3s-agent log lines on $(hostname) ---"
                journalctl -u k3s-agent -n 40 --no-pager -o cat 2>/dev/null || true
                echo "--- connectivity to {{c.FirstServerIp}}:6443 ---"
                curl -sk -m 5 -o /dev/null -w '%{http_code}\n' "https://{{c.FirstServerIp}}:6443/ping" || echo "cannot reach https://{{c.FirstServerIp}}:6443"
                if journalctl -u k3s-agent --no-pager 2>/dev/null | grep -q 'Node password rejected'; then
                  echo "Hint: a node named {{nodeName}} is already known to the cluster with a different password."
                fi
                echo "k3s-agent on $(hostname) did not become ready within {{AgentStartTimeoutSeconds}}s (state: $state)"
              } >&2
              exit 1
            fi

            """);
        sb.AppendLine("echo \"k3s agent running on $(hostname)\"");
        return sb.ToString();
    }

    private const int AgentStartTimeoutSeconds = 300;

    /// <summary>
    /// Removes any Kubernetes node object and k3s node-password secret left under this name (e.g. by a VM that
    /// was destroyed without being drained). Otherwise a new VM re-using the name is rejected by the server
    /// ("Node password rejected") and never registers.
    /// </summary>
    public static string ForgetNode(string nodeName) => Kubeconfig + $"""
        kubectl delete node '{nodeName}' --ignore-not-found --wait=false
        kubectl -n kube-system delete secret '{nodeName}.node-password.k3s' --ignore-not-found
        """;

    public static string InstallHelm(ClusterInstallContext c) => $"""
        if ! command -v helm >/dev/null 2>&1; then
          curl -sSfL --retry 5 --retry-delay 3 --retry-all-errors '{c.HelmInstallScriptUrl}' | bash
        fi
        helm version --short
        """;

    /// <summary>Installs Cilium (kube-proxy replacement, L2 LB announcements, ingress controller) and the ingress VIP pool.</summary>
    public static string InstallCilium(ClusterInstallContext c) => Kubeconfig + $$"""
        helm repo add cilium https://helm.cilium.io --force-update >/dev/null
        cat > /root/cilium-values.yaml <<'EOF'
        kubeProxyReplacement: true
        k8sServiceHost: "{{c.FirstServerIp}}"
        k8sServicePort: 6443
        ipam:
          mode: cluster-pool
          operator:
            clusterPoolIPv4PodCIDRList: ["10.42.0.0/16"]
        operator:
          replicas: 1
        l2announcements:
          enabled: true
        k8sClientRateLimit:
          qps: 20
          burst: 40
        externalIPs:
          enabled: true
        ingressController:
          enabled: true
          default: true
          loadbalancerMode: shared
          service:
            annotations:
              lbipam.cilium.io/ips: "{{c.IngressIp}}"
        hubble:
          relay:
            enabled: true
          ui:
            enabled: true
        EOF
        # No --wait: helm would block until the cilium-ingress LoadBalancer Service has an IP, but that IP
        # comes from the CiliumLoadBalancerIPPool created below (its CRD only exists once Cilium runs).
        helm upgrade --install cilium cilium/cilium --version '{{c.CiliumVersion}}' \
          --namespace kube-system -f /root/cilium-values.yaml --timeout 15m
        kubectl -n kube-system rollout status ds/cilium --timeout=15m
        kubectl -n kube-system rollout status deploy/cilium-operator --timeout=10m
        for i in $(seq 1 60); do
          kubectl get crd ciliumloadbalancerippools.cilium.io ciliuml2announcementpolicies.cilium.io >/dev/null 2>&1 && break
          sleep 5
        done
        kubectl wait --for condition=established --timeout=5m crd/ciliumloadbalancerippools.cilium.io crd/ciliuml2announcementpolicies.cilium.io
        cat <<'EOF' | kubectl apply -f -
        apiVersion: cilium.io/v2alpha1
        kind: CiliumLoadBalancerIPPool
        metadata:
          name: ingress-vip
        spec:
          blocks:
            - start: "{{c.IngressIp}}"
              stop: "{{c.IngressIp}}"
        ---
        apiVersion: cilium.io/v2alpha1
        kind: CiliumL2AnnouncementPolicy
        metadata:
          name: default-l2
        spec:
          loadBalancerIPs: true
          externalIPs: true
          interfaces:
            - ^eth[0-9]+
            - ^ens[0-9]+
            - ^enp[0-9s]+
        EOF
        for i in $(seq 1 60); do
          ip=$(kubectl -n kube-system get svc cilium-ingress -o jsonpath='{.status.loadBalancer.ingress[0].ip}' 2>/dev/null || true)
          [ "$ip" = "{{c.IngressIp}}" ] && break
          sleep 5
        done
        kubectl -n kube-system get svc cilium-ingress
        echo "cilium installed"
        """;

    public static string WaitForNodesReady(IEnumerable<string> nodeNames) =>
        Kubeconfig + string.Join('\n', nodeNames.Select(n =>
            $"for i in $(seq 1 60); do kubectl get node '{n}' >/dev/null 2>&1 && break; sleep 5; done\n" +
            $"kubectl wait --for=condition=Ready 'node/{n}' --timeout=10m")) + "\nkubectl get nodes -o wide\n";

    public static string InstallArgoCd(ClusterInstallContext c, string adminPasswordBcrypt) => Kubeconfig + $$"""
        helm repo add argo https://argoproj.github.io/argo-helm --force-update >/dev/null
        umask 077
        cat > /root/argocd-values.yaml <<'EOF'
        global:
          domain: "{{c.ArgoCdHost}}"
        configs:
          params:
            server.insecure: true
          secret:
            argocdServerAdminPassword: '{{adminPasswordBcrypt}}'
            argocdServerAdminPasswordMtime: "{{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}}"
        server:
          ingress:
            enabled: true
            ingressClassName: cilium
        EOF
        helm upgrade --install argocd argo/argo-cd --version '{{c.ArgoCdChartVersion}}' \
          --namespace argocd --create-namespace -f /root/argocd-values.yaml --wait --timeout 15m
        kubectl -n argocd rollout status deploy/argocd-server --timeout=10m
        echo "argocd installed"
        """;

    /// <summary>Applies a manifest (multi-document YAML) on the first server.</summary>
    public static string ApplyManifest(string yaml) => Kubeconfig + $"""
        cat <<'__MANIFEST_EOF__' | kubectl apply -f -
        {yaml.TrimEnd()}
        __MANIFEST_EOF__
        """;

    public static string ReadKubeconfig() => "cat /etc/rancher/k3s/k3s.yaml";

    /// <summary>Prints one line per registered Kubernetes node: "&lt;name&gt; &lt;True|False|Unknown&gt;" (Ready condition).</summary>
    public static string ListNodes() => Kubeconfig + """
        kubectl get nodes -o jsonpath='{range .items[*]}{.metadata.name}{" "}{.status.conditions[?(@.type=="Ready")].status}{"\n"}{end}'
        """;

    public const string CephCsiNamespace = "ceph-csi-rbd";

    /// <summary>
    /// Installs ceph-csi (RBD) against the Proxmox Ceph cluster, creates the default StorageClass and proves it
    /// works by provisioning (and deleting) a small test volume. Safe to run again.
    /// </summary>
    public static string InstallCephCsi(CephOptions ceph, string clusterName, int provisionerReplicas)
    {
        static string Q(string s) => System.Text.Json.JsonSerializer.Serialize(s); // JSON strings are valid YAML
        var monitors = string.Join("\n", ceph.Monitors.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => $"      - {Q(m.Trim())}"));
        var radosNs = string.IsNullOrWhiteSpace(ceph.RadosNamespace) ? "" : $"\n    rbd:\n      radosNamespace: {Q(ceph.RadosNamespace.Trim())}";
        const string secret = "csi-rbd-secret";
        const string ns = CephCsiNamespace;

        return Kubeconfig + $$"""
            helm repo add ceph-csi https://ceph.github.io/csi-charts --force-update >/dev/null
            umask 077
            cat > /root/ceph-csi-values.yaml <<'__VALUES_EOF__'
            csiConfig:
              - clusterID: {{Q(ceph.ClusterId)}}
                monitors:
            {{monitors}}{{radosNs}}
            provisioner:
              replicaCount: {{provisionerReplicas}}
            __VALUES_EOF__
            kubectl create namespace {{ns}} --dry-run=client -o yaml | kubectl apply -f -
            cat <<'__MANIFEST_EOF__' | kubectl apply -f -
            apiVersion: v1
            kind: Secret
            metadata:
              name: {{secret}}
              namespace: {{ns}}
            stringData:
              userID: {{Q(ceph.UserId)}}
              userKey: {{Q(ceph.CleanUserKey)}}
            ---
            apiVersion: storage.k8s.io/v1
            kind: StorageClass
            metadata:
              name: {{Q(ceph.StorageClassName)}}
              annotations:
                storageclass.kubernetes.io/is-default-class: "true"
            provisioner: rbd.csi.ceph.com
            parameters:
              clusterID: {{Q(ceph.ClusterId)}}
              pool: {{Q(ceph.Pool)}}
              imageFeatures: {{Q(ceph.ImageFeatures)}}
              volumeNamePrefix: {{Q(clusterName + "-")}}
              csi.storage.k8s.io/fstype: ext4
              csi.storage.k8s.io/provisioner-secret-name: {{secret}}
              csi.storage.k8s.io/provisioner-secret-namespace: {{ns}}
              csi.storage.k8s.io/controller-expand-secret-name: {{secret}}
              csi.storage.k8s.io/controller-expand-secret-namespace: {{ns}}
              csi.storage.k8s.io/node-stage-secret-name: {{secret}}
              csi.storage.k8s.io/node-stage-secret-namespace: {{ns}}
            reclaimPolicy: {{ceph.ReclaimPolicy}}
            allowVolumeExpansion: true
            mountOptions:
              - discard
            __MANIFEST_EOF__
            helm upgrade --install ceph-csi-rbd ceph-csi/ceph-csi-rbd --version '{{ceph.ChartVersion}}' \
              --namespace {{ns}} -f /root/ceph-csi-values.yaml --timeout 5m

            # Wait ourselves (not helm --wait) so a stuck pod is reported with its reason instead of "context deadline exceeded".
            ceph_diag() {
              {
                echo "--- ceph-csi pods ---"
                kubectl -n {{ns}} get pods -o wide
                for p in $(kubectl -n {{ns}} get pods --no-headers 2>/dev/null | awk '{split($2,r,"/"); if (r[1]!=r[2] || $3!="Running") print $1}'); do
                  echo "--- $p ---"
                  kubectl -n {{ns}} get pod "$p" -o jsonpath='{range .status.containerStatuses[*]}{.name}{": "}{.state}{"\n"}{end}'
                  kubectl -n {{ns}} describe pod "$p" | sed -n '/^Events:/,$p' | tail -n 12
                  kubectl -n {{ns}} logs "$p" --all-containers --tail=15 2>/dev/null | tail -n 30 || true
                done
                echo "--- recent warnings ---"
                kubectl -n {{ns}} get events --field-selector type=Warning --sort-by=.lastTimestamp 2>/dev/null | tail -n 15
              } >&2
            }
            for r in $(kubectl -n {{ns}} get deploy,ds -o name); do
              if ! kubectl -n {{ns}} rollout status "$r" --timeout=10m; then
                echo "ceph-csi component $r did not become ready" >&2
                ceph_diag
                exit 1
              fi
            done

            # Prove the Ceph connection and credentials work with a throw-away volume.
            kubectl -n {{ns}} delete pvc ceph-smoke-test --ignore-not-found --wait=true
            cat <<'__PVC_EOF__' | kubectl apply -f -
            apiVersion: v1
            kind: PersistentVolumeClaim
            metadata:
              name: ceph-smoke-test
              namespace: {{ns}}
            spec:
              accessModes: [ReadWriteOnce]
              resources:
                requests:
                  storage: 1Gi
            __PVC_EOF__
            if ! kubectl -n {{ns}} wait --for=jsonpath='{.status.phase}'=Bound pvc/ceph-smoke-test --timeout=3m; then
              {
                kubectl -n {{ns}} describe pvc ceph-smoke-test | tail -n 15
                kubectl -n {{ns}} logs deploy/ceph-csi-rbd-provisioner -c csi-rbdplugin --tail=20 2>/dev/null || true
                ceph_diag
                echo "Ceph test volume was not provisioned: check monitors ({{string.Join(", ", ceph.Monitors)}}) are reachable from the VMs, and the pool/user/key"
              } >&2
              kubectl -n {{ns}} delete pvc ceph-smoke-test --wait=false || true
              exit 1
            fi
            kubectl -n {{ns}} delete pvc ceph-smoke-test --wait=true --timeout=2m
            kubectl get storageclass
            echo "Ceph RBD storage ready (pool {{ceph.Pool}}, default class {{ceph.StorageClassName}})"
            """;
    }

    /// <summary>
    /// Before a cluster is destroyed: removes workloads and claims so ceph-csi deletes the RBD images instead of
    /// leaving them orphaned in the pool. Best effort; prints any volumes that remain.
    /// </summary>
    public static string ReleaseVolumes() => Kubeconfig + $$"""
        k() { kubectl --request-timeout=20s "$@"; }
        if ! k get --raw=/readyz >/dev/null 2>&1; then echo "Kubernetes API not reachable; skipping volume cleanup"; exit 0; fi
        if [ -z "$(k get pv -o name 2>/dev/null)" ]; then echo "No persistent volumes"; exit 0; fi
        echo "$(k get pv --no-headers 2>/dev/null | wc -l) persistent volume(s) to release"

        # Stop Argo CD without cascading: drop the Applications' finalizers (only the Argo CD controller could clear
        # them) and scale it to zero, so it neither blocks nor recreates what is removed below.
        for app in $(k -n argocd get applications.argoproj.io -o name 2>/dev/null); do
          k -n argocd patch "$app" --type=json -p '[{"op":"remove","path":"/metadata/finalizers"}]' >/dev/null 2>&1 || true
        done
        k -n argocd scale deploy,statefulset --all --replicas=0 >/dev/null 2>&1 || true

        # Delete whole namespaces, so operators (e.g. CloudNativePG) go with the pods they would otherwise recreate.
        # Once the pods are gone their claims are deleted and ceph-csi removes the RBD images.
        for ns in $(k get ns -o jsonpath='{.items[*].metadata.name}'); do
          case "$ns" in kube-system|kube-public|kube-node-lease|default|{{CephCsiNamespace}}) continue ;; esac
          k delete namespace "$ns" --wait=false >/dev/null 2>&1 || true
        done
        k -n default delete all,pvc --all --wait=false >/dev/null 2>&1 || true

        for i in $(seq 1 48); do
          n=$(k get pv --no-headers 2>/dev/null | wc -l)
          [ "$n" -eq 0 ] && break
          [ $((i % 6)) -eq 0 ] && echo "  $n volume(s) still being released..."
          sleep 5
        done
        left=$(k get pv -o custom-columns='PV:.metadata.name,IMAGE:.spec.csi.volumeAttributes.imageName,POLICY:.spec.persistentVolumeReclaimPolicy' --no-headers 2>/dev/null || true)
        if [ -n "$left" ]; then
          echo "WARNING: these volumes were not released; remove their RBD images by hand if needed:"
          echo "$left"
        else
          echo "All persistent volumes released"
        fi
        """;

    public static string DrainAndDeleteNode(string nodeName) => Kubeconfig + $"""
        if kubectl get node '{nodeName}' >/dev/null 2>&1; then
          kubectl cordon '{nodeName}'
          kubectl drain '{nodeName}' --ignore-daemonsets --delete-emptydir-data --force --timeout=10m || echo "drain timed out, continuing"
          kubectl delete node '{nodeName}' --wait=true
        else
          echo "node {nodeName} not registered, nothing to drain"
        fi
        """;

    /// <summary>Rewrites the k3s kubeconfig to point at the cluster's API host and names its entries after the cluster.</summary>
    public static string RewriteKubeconfig(string raw, string clusterName, string apiServer)
    {
        var lines = raw.Replace("\r\n", "\n").Split('\n').Select(l =>
        {
            var t = l.TrimStart();
            var indent = l[..(l.Length - t.Length)];
            if (t.StartsWith("server: https://127.0.0.1:6443")) return $"{indent}server: https://{apiServer}:6443";
            if (t == "name: default" || t == "- name: default") return l.Replace("default", clusterName);
            if (t == "cluster: default") return $"{indent}cluster: {clusterName}";
            if (t == "user: default") return $"{indent}user: {clusterName}";
            if (t == "current-context: default") return $"{indent}current-context: {clusterName}";
            return l;
        });
        return string.Join('\n', lines);
    }
}
