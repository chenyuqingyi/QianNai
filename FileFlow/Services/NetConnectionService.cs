using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FileFlow.Models;

namespace FileFlow.Services;

/// <summary>
/// 云盘 / NAS 网络位置的凭据保存与连接建立。
/// 密码用 DPAPI（当前用户）加密后存入配置——只有同一台机器的同一 Windows 账户能解密。
/// 有账号密码的 UNC 路径在导航前用 net use 建立 SMB 会话（幂等，已连接时重复调用无害）。
/// </summary>
public static class NetConnectionService
{
    public static string Encrypt(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(data);
    }

    public static string Decrypt(string encrypted)
    {
        if (string.IsNullOrEmpty(encrypted)) return "";
        try
        {
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch
        {
            return "";   // 换了机器 / 换了 Windows 账户 → 解不开，视为未设置
        }
    }

    /// <summary>
    /// 确保网络路径可达。带账号密码的 UNC 路径先建立 SMB 会话；
    /// 其余路径靠系统已保存的凭据快速探测。返回 null = 成功，否则为错误描述。
    /// </summary>
    public static string? EnsureConnected(string path, string? user, string? encryptedPassword, AppState? state = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "路径为空";

        bool unc = path.StartsWith("\\\\");
        string password = Decrypt(encryptedPassword ?? "");

        if (unc && !string.IsNullOrEmpty(user))
        {
            string target = ShareRoot(path);
            string args = $"use \"{target}\" /user:{user}" +
                          (password.Length > 0 ? $" \"{password}\"" : "") +
                          " /persistent:yes";
            string output = RunNet(args, out int code);

            // 0 = 建立成功；1219 = 同服务器已有其他凭据的会话（连接本身可用）；
            // 2  = 已存在同名连接。其余视为失败。
            if (code != 0 && code != 1219 && code != 2)
                return $"连接失败（{code}）：{FirstLine(output)}";
            return null;
        }

        bool ok;
        try
        {
            // Wait(TimeSpan) 的返回值表示「任务是否按时结束」，不是目录是否存在；
            // 必须再取 Result 才是探测结果，否则任何路径都会被判为已连接。
            var probe = Task.Run(() => Directory.Exists(path));
            ok = probe.Wait(TimeSpan.FromSeconds(6)) && probe.Result;
        }
        catch
        {
            ok = false;
        }
        return ok ? null : "无法访问该路径（未开机 / 断网 / 权限不足）";
    }

    /// <summary>UNC 子目录 → 共享根：\\server\share\sub → \\server\share</summary>
    private static string ShareRoot(string uncPath)
    {
        string p = uncPath.TrimEnd('\\');
        int serverEnd = p.IndexOf('\\', 2);
        if (serverEnd < 0) return p;

        int shareEnd = p.IndexOf('\\', serverEnd + 1);
        return shareEnd > 0 ? p.Substring(0, shareEnd) : p;
    }

    // ============================================================ 映射网络驱动器

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource,
        string? password, string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    /// <summary>找一个未被占用的盘符（Z → Y → …），返回 "Z:" 形式；无可用返回 null。</summary>
    public static string? FirstFreeDriveLetter()
    {
        try
        {
            uint mask = GetLogicalDrives();
            for (char c = 'Z'; c >= 'D'; c--)
            {
                int bit = c - 'A';
                if ((mask & (1u << bit)) == 0) return c + ":";
            }
        }
        catch { }
        return null;
    }

    /// <summary>把 UNC 共享映射为本地盘符（WNetAddConnection2）。返回 null = 成功。</summary>
    public static string? MapNetworkDrive(string uncPath, string driveLetter,
        string? user, string? encryptedPassword)
    {
        if (!uncPath.StartsWith("\\\\")) return "只能映射 UNC 网络路径（\\\\服务器\\共享）";
        string letter = driveLetter.TrimEnd('\\').TrimEnd(':').ToUpperInvariant();
        if (letter.Length != 1) return "盘符无效";

        var nr = new NETRESOURCE
        {
            dwType = 1,             // RESOURCETYPE_DISK
            lpLocalName = letter + ":",
            lpRemoteName = ShareRoot(uncPath),
        };
        string? pwd = Decrypt(encryptedPassword ?? "");
        int code = WNetAddConnection2(ref nr, pwd.Length > 0 ? pwd : null,
            string.IsNullOrEmpty(user) ? null : user, 0);
        return code switch
        {
            0 => null,
            85 => "盘符已被占用",
            1200 => "网络路径格式不正确",
            1326 => "用户名或密码错误",
            53 => "找不到网络路径（服务器未开机或共享不存在）",
            1219 => "该服务器已用其他凭据连接，请先断开",
            _ => $"映射失败（Win32 错误 {code}）",
        };
    }

    /// <summary>断开映射的网络驱动器。返回 null = 成功。</summary>
    public static string? UnmapNetworkDrive(string driveLetter)
    {
        string letter = driveLetter.TrimEnd('\\');
        if (!letter.EndsWith(':')) letter += ":";
        int code = WNetCancelConnection2(letter, 0, force: false);
        return code switch
        {
            0 => null,
            2250 => "该盘符不是网络映射",
            _ => $"断开失败（Win32 错误 {code}）",
        };
    }

    /// <summary>判断一个盘符是否是网络映射（远程盘符）。</summary>
    public static bool IsMappedDrive(string path)
    {
        try
        {
            string root = path.TrimEnd('\\');
            if (root.Length < 2 || root[1] != ':') return false;
            var di = new DriveInfo(root[..2]);
            return di.DriveType == DriveType.Network;
        }
        catch { return false; }
    }

    private static string RunNet(string args, out int exitCode)
    {
        try
        {
            var psi = new ProcessStartInfo("net", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null)
            {
                exitCode = -1;
                return "无法启动 net 命令";
            }
            string output = proc.StandardOutput.ReadToEnd() + proc.StandardError.ReadToEnd();
            proc.WaitForExit(10000);
            exitCode = proc.ExitCode;
            return output.Trim();
        }
        catch (Exception ex)
        {
            exitCode = -1;
            return ex.Message;
        }
    }

    private static string FirstLine(string s)
        => s.Split('\n')[0].Trim();
}
