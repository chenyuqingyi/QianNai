using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using FileFlow.Models;
using FileFlow.Services;
using FileFlow.Views;

namespace FileFlow;

/// <summary>
/// 私密空间：隐藏目录 + 密码校验 + 锁定时 ACL 拒绝读取。
/// 解锁后就是一个普通文件夹，拖入/新建/修改都照常；锁定/退出/闲置超时会重新加锁。
/// </summary>
public partial class MainWindow
{
    // 闲置自动锁定分钟数：设置页可调（1-720），调试时可用 FF_DEV_VAULT_IDLE 覆盖
    private int VaultIdleMinutes
    {
        get
        {
#if DEBUG
            if (int.TryParse(Environment.GetEnvironmentVariable("FF_DEV_VAULT_IDLE"), out int m) && m > 0)
                return m;
#endif
            return Math.Clamp(_state.VaultIdleMinutes, 1, 720);
        }
    }
    private DispatcherTimer? _vaultIdle;
    private DateTime _vaultActivity = DateTime.Now;

    private async void Vault_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!VaultService.Created)
            {
                if (!CreateVaultInteractive()) return;
            }
            else if (VaultService.IsLocked)
            {
                if (!UnlockVaultInteractive()) return;
                ShowToast("私密空间已解锁");
            }

            await NavigateAsync(VaultService.VaultPath);
        }
        catch (Exception ex)
        {
            ShowToast("私密空间操作失败：" + ex.Message, true);
        }
    }

    private bool CreateVaultInteractive()
    {
        // 首次创建：弹模式选择（浅层 = 隐藏 + 权限锁定；深度 = AES 内容加密）
        bool askMode = string.IsNullOrEmpty(_state.VaultCryptoMode);
        var dlg = new VaultDialog(create: true, cryptoMode: askMode) { Owner = this };
        if (dlg.ShowDialog() != true) return false;

        string mode = askMode ? dlg.CryptoMode : _state.VaultCryptoMode;
        _state.VaultCryptoMode = mode;
        StateStore.Save(_state);

        VaultService.Create(dlg.Password, mode);
        if (mode == "deep")
            VaultService.Unlock(dlg.Password);   // 深度模式要派生密钥并加载（空）索引
        else
            VaultService.Unlock();               // 创建后直接进入，不用二次输入
        StartVaultIdle();
        UpdateVaultUi();
        ShowToast(mode == "deep"
            ? "私密空间已创建（深度加密）：文件内容与文件名均已加密"
            : "私密空间已创建；锁定后其他程序将无法读取");
        return true;
    }

    private bool UnlockVaultInteractive()
    {
        var dlg = new VaultDialog(create: false, pwd => VaultService.Verify(pwd)) { Owner = this };
        if (dlg.ShowDialog() != true) return false;

        if (!VaultService.Unlock(dlg.Password)) return false;
        StartVaultIdle();
        UpdateVaultUi();
        return true;
    }

    // ============================================================ 单个文件夹锁

    private void LockFolder(FileItem item)
    {
        if (FolderLockService.IsSensitive(item.FullPath))
        {
            ShowToast("这个目录不允许上锁", true);
            return;
        }

        var dlg = new VaultDialog(create: true, null, "锁定文件夹",
            $"为「{item.Name}」设置独立密码。默认用 ACL 阻止其他程序读取；也可勾选「仅隐藏」。",
            "密码会明文归档到私密空间的「文件夹密码簿.txt」：只需记住私密空间密码，随时可以找回。",
            showHideOnly: true)
        { Owner = this };
        if (dlg.ShowDialog() != true) return;

        string mode = dlg.HideOnly ? "hide" : "acl";
        bool wasLocked = VaultService.IsLocked;
        try
        {
            if (!VaultService.Created)
            {
                bool askMode = string.IsNullOrEmpty(_state.VaultCryptoMode);
                var create = new VaultDialog(create: true, cryptoMode: askMode) { Owner = this };
                if (create.ShowDialog() != true) return;
                string vMode = askMode ? create.CryptoMode : _state.VaultCryptoMode;
                _state.VaultCryptoMode = vMode;
                StateStore.Save(_state);

                VaultService.Create(create.Password, vMode);
                if (vMode == "deep") VaultService.Unlock(create.Password);
                else VaultService.Unlock();          // 归档密码簿需要写入
                UpdateVaultUi();
            }
            else if (wasLocked && !UnlockVaultForBook())
            {
                return;
            }

            FolderLockService.LockFolder(item.FullPath, dlg.Password, mode);
            VaultService.WriteBookEntry(item.FullPath, dlg.Password,
                dlg.HideOnly ? "设置密码（仅隐藏）" : "设置密码（权限锁定）");
        }
        catch (Exception ex)
        {
            ShowToast("锁定文件夹失败：" + ex.Message, true);
            return;
        }
        finally
        {
            if (wasLocked && !VaultService.IsLocked)
            {
                try { VaultService.Lock(); } catch { }
                UpdateVaultUi();
            }
        }

        Rebuild();
        ShowToast(dlg.HideOnly
            ? "文件夹已隐藏；密码已归档到私密空间"
            : "文件夹已锁定；密码已归档到私密空间");
    }

    /// <summary>归档密码前临时解锁私密空间（会明确告知用途）。</summary>
    private bool UnlockVaultForBook()
    {
        var dlg = new VaultDialog(create: false, pwd => VaultService.Verify(pwd), "解锁私密空间",
            "把文件夹密码写入私密空间的密码簿需要先解锁私密空间。")
        { Owner = this };
        if (dlg.ShowDialog() != true) return false;
        if (!VaultService.Unlock(dlg.Password)) return false;

        UpdateVaultUi();
        return true;
    }

    private bool UnlockFolderInteractive(string path)
    {
        string name = Path.GetFileName(path.TrimEnd('\\'));
        var dlg = new VaultDialog(create: false, pwd => FolderLockService.Verify(path, pwd), "解锁文件夹",
            $"输入「{name}」的独立密码。",
            "忘了密码？用私密空间密码解锁私密空间，在「文件夹密码簿.txt」里找回。")
        { Owner = this };
        if (dlg.ShowDialog() != true) return false;

        if (!FolderLockService.UnlockFolder(path, dlg.Password)) return false;
        StartVaultIdle();
        Rebuild();
        ShowToast($"已解锁「{name}」");
        return true;
    }

    private void RelockFolder(FileItem item)
    {
        try
        {
            FolderLockService.Relock(item.FullPath);
            Rebuild();
            ShowToast("文件夹已重新锁定");
        }
        catch (Exception ex)
        {
            ShowToast("锁定失败：" + ex.Message, true);
        }
    }

    private async void LockVault_Click(object sender, RoutedEventArgs e) => await LockVaultAsync(manual: true);

    private async Task LockVaultAsync(bool manual)
    {
        if (VaultService.IsLocked) return;

        // 先把停留在私密空间里的标签页移走，否则刷新会撞上被拒绝访问的目录
        string home = DefaultFolder();
        foreach (var tab in _tabs)
        {
            foreach (var pane in new[] { tab.Left, tab.Right })
                if (VaultService.IsInside(pane.Cwd)) pane.Cwd = home;
        }

        try
        {
            int leftover = VaultService.Lock();
            StopVaultIdle();
            UpdateVaultUi();
            ShowToast(manual ? "私密空间已锁定" : $"闲置超过 {VaultIdleMinutes} 分钟，私密空间已自动锁定");
            if (leftover > 0)
                ShowToast($"{leftover} 个临时解密副本仍被其他程序占用，关闭相关程序后会在下次锁定时自动清理", true);
        }
        catch (Exception ex)
        {
            ShowToast("锁定失败：" + ex.Message, true);
            return;
        }

        await NavigateAsync(_cwd, push: false);
    }

    private void UpdateVaultUi()
    {
        bool created = VaultService.Created;
        bool locked = !created || VaultService.IsLocked;

        VaultState.Text = !created ? "未设置" : locked ? "已锁定" : "已解锁";
        VaultIcon.Data = (Geometry)FindResource(locked ? "Ico.Lock" : "Ico.Unlock");
    }

    // ============================================================ 闲置自动锁定
    private void StartVaultIdle()
    {
        _vaultIdle ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(VaultIdleMinutes <= 1 ? 5 : 30),
        };
        _vaultIdle.Tick -= VaultIdle_Tick;
        _vaultIdle.Tick += VaultIdle_Tick;
        _vaultActivity = DateTime.Now;
        _vaultIdle.Start();
    }

    private void StopVaultIdle() => _vaultIdle?.Stop();

    private void VaultIdle_Tick(object? sender, EventArgs e)
    {
        bool vaultOpen = !VaultService.IsLocked;
        bool foldersOpen = FolderLockService.AnyUnlocked;

        if (!vaultOpen && !foldersOpen)
        {
            StopVaultIdle();
            return;
        }

        if ((DateTime.Now - _vaultActivity).TotalMinutes < VaultIdleMinutes) return;

        if (foldersOpen)
        {
            FolderLockService.RelockUnlocked();
            Rebuild();
            ShowToast($"闲置超过 {VaultIdleMinutes} 分钟，已重新锁定文件夹");
        }
        if (vaultOpen) _ = LockVaultAsync(manual: false);
    }

    /// <summary>窗口任意输入都算活动，重置闲置计时。</summary>
    private void NoteVaultActivity()
    {
        if (VaultService.IsLocked && !FolderLockService.AnyUnlocked) return;
        _vaultActivity = DateTime.Now;
    }

    // ============================================================ 移入私密空间
    private bool CanMoveIntoVault()
        => _selected.Count > 0
           && _selected.All(p => !VaultService.IsInside(p) && !FolderLockService.IsLockedPath(p));

    private void MoveIntoVault()
    {
        var paths = _selected.ToList();
        if (paths.Count == 0) return;

        try
        {
            if (!VaultService.Created)
            {
                if (!CreateVaultInteractive()) return;
            }
            else if (VaultService.IsLocked)
            {
                if (!UnlockVaultInteractive()) return;
            }

            // 让用户选择移入方式：移动（默认，原文件删除）或复制（保留原文件）
            var choice = ConfirmWindow.AskChoice(this, "移入私密空间",
                VaultService.Mode == "deep"
                    ? "深度加密模式下文件会被加密收纳进私密空间。选择移入方式："
                    : "选择移入私密空间的方式：",
                string.Join("\n", paths.Take(6).Select(Path.GetFileName)) +
                    (paths.Count > 6 ? $"\n…等 {paths.Count} 项" : ""),
                "移动（删除原文件）", "复制（保留原文件）", danger: true);
            if (choice == ConfirmWindow.ConfirmChoice.None) return;
            bool move = choice == ConfirmWindow.ConfirmChoice.Ok;

            var (ok, errors, _) = FileSystemService.Transfer(paths, VaultService.VaultPath, cut: move);
            if (ok > 0)
                ShowToast($"已{(move ? "移入" : "复制入")}私密空间（{ok} 项）");
            if (errors.Count > 0) ShowToast(errors[0], true);
            _ = ReloadAsync(keepSelection: false);
        }
        catch (Exception ex)
        {
            ShowToast("移入失败：" + ex.Message, true);
        }
    }
}
