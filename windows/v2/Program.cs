using System.Drawing;

namespace LightClip.V2;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using Mutex mutex = new(false, "Local\\LightClip.Windows.v2", out bool createdNew);
        if (!createdNew)
        {
            if (args.Contains("--background", StringComparer.OrdinalIgnoreCase)) return;
            MessageBox.Show("LightClip 已经在运行。", "LightClip", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, _) => MessageBox.Show(
            "LightClip 遇到错误；已有配对数据和临时文件保持不变。", "LightClip",
            MessageBoxButtons.OK, MessageBoxIcon.Error);
        using MainForm form = new(args.Contains("--background", StringComparer.OrdinalIgnoreCase));
        Application.Run(form);
    }
}

internal sealed class MainForm : Form
{
    private const int WmClipboardUpdate = 0x031D;
    private readonly bool _background;
    private readonly CoreClient _core = new();
    private readonly Dictionary<long, List<string>> _staged = [];
    private readonly ToolStripMenuItem _statusItem = new("尚未加入群组") { Enabled = false };
    private readonly ToolStripMenuItem _joinItem = new("加入 / 修改密码…");
    private readonly ToolStripMenuItem _leaveItem = new("退出群组") { Enabled = false };
    private readonly ToolStripMenuItem _autoStartItem = new("登录时自动启动")
    {
        CheckOnClick = true,
        Enabled = false,
    };
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _sweep = new() { Interval = 5 * 60 * 1000 };
    private readonly System.Windows.Forms.Timer _passwordRetry = new() { Interval = 30 * 1000 };
    private readonly Icon _icon;
    private static readonly TimeSpan[] ReconnectBackoff =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];
    private long _generation;
    private uint _lastSequence;
    private uint _lastCaptureSequence;
    private bool _joined;
    private bool _joinPending;
    private bool _joinInFlight;
    private bool _wantConnection;
    private bool _autoStartEnabled = true;
    private bool _startupApprovalDisabled;
    private bool _startupRepairPending;
    private bool _savePreferencesPending;
    private bool _cleanupPending;
    private bool _passwordReadPending;
    private string? _pendingPassword;
    private string? _password;
    private CancellationTokenSource? _reconnectCts;
    private int _reconnectAttempt;
    private int _closing;

    public MainForm(bool background)
    {
        _background = background;
        Text = "LightClip";
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-32000, -32000);
        ClientSize = new Size(1, 1);

        _icon = LoadIcon();
        ContextMenuStrip menu = new();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_joinItem);
        menu.Items.Add(_leaveItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出 LightClip", null, (_, _) => ExitApplication());
        _joinItem.Click += (_, _) => ShowJoinDialog();
        _leaveItem.Click += (_, _) => LeaveGroup();
        _autoStartItem.Click += (_, _) => ToggleAutoStart();
        _tray = new NotifyIcon
        {
            Icon = _icon,
            Visible = true,
            Text = "LightClip · 尚未加入群组",
            ContextMenuStrip = menu,
        };
        _tray.DoubleClick += (_, _) =>
        {
            if (_password is not null || _passwordReadPending)
                _tray.ShowBalloonTip(3000, "轻剪 LAN", _statusItem.Text ?? "正在连接", ToolTipIcon.Info);
            else
                ShowJoinDialog();
        };

        _core.Status += OnCoreStatus;
        _core.Apply += OnCoreApply;
        _core.Captured += OnCoreCaptured;
        _core.Exited += OnCoreExited;
        _core.Error += OnCoreError;
        _sweep.Tick += (_, _) => SweepStaging();
        _sweep.Start();
        _passwordRetry.Tick += (_, _) => RetryPasswordPersistence();
        _ = Handle;
        FormClosed += (_, _) => DisposeResources();
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!ClipboardBridge.AddListener(Handle))
        {
            SetStatus("剪贴板监听启动失败；请重新打开 LightClip");
        }

        _lastSequence = ClipboardBridge.Sequence;
        if (!RecreatingHandle) BeginInvoke((Action)InitializeGroup);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmClipboardUpdate)
        {
            OnClipboardChanged();
            message.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref message);
    }

    private void InitializeGroup()
    {
        if (Volatile.Read(ref _closing) != 0) return;
        SweepStaging();
        RestoreSavedGroup(firstLaunch: true);
    }

    private void RestoreSavedGroup(bool firstLaunch)
    {
        V2ConfigStore.StartupPreference preference = V2ConfigStore.LoadStartupPreference();
        if (preference.Unavailable)
        {
            _passwordReadPending = true;
            StartCredentialRetry();
            SetStatus("用户配置暂不可用，稍后自动重试");
            return;
        }
        _autoStartEnabled = preference.Enabled;
        _autoStartItem.Checked = _autoStartEnabled;
        string? saved = V2ConfigStore.TryLoadPassword(out bool unavailable);
        if (saved is not null)
        {
            _passwordReadPending = false;
            _password = saved;
            _autoStartItem.Enabled = true;
            RepairStartupPreference();
            if (!preference.AutoJoin)
            {
                SetStatus("已保存密码；已退出群组，请从托盘重新加入");
                return;
            }

            _wantConnection = true;
            _joined = false;
            SetStatus("已保存密码；正在连接群组…");
            ConnectNow(resetBackoff: true);
        }
        else if (unavailable)
        {
            // Preserve an unreadable DPAPI file and retry the actual read in the
            // background. Do not prompt on every --background launch merely
            // because the profile or DPAPI service was temporarily unavailable.
            _passwordReadPending = true;
            StartCredentialRetry();
            SetStatus("已保存密码暂时无法解密；正在后台重试");
            _autoStartItem.Enabled = true;
        }
        else
        {
            _passwordReadPending = false;
            SetStatus("还没有保存的群组，可从托盘加入");
            if (firstLaunch && !_background)
            {
                BeginInvoke((Action)ShowJoinDialog);
            }
        }
    }

    private bool TryStartCore()
    {
        if (_core.IsRunning)
        {
            return true;
        }

        try
        {
            _core.Start();
            return true;
        }
        catch (FileNotFoundException)
        {
            SetStatus("核心不可用；请保持 LightClipCore.exe 与 LightClip.exe 同目录");
        }
        catch
        {
            SetStatus("核心暂时不可用；将稍后重试");
        }

        return false;
    }

    private void RepairStartupPreference()
    {
        try
        {
            V2ConfigStore.StartupRepairResult result = V2ConfigStore.EnsureStartup(_autoStartEnabled);
            _startupRepairPending = false;
            _startupApprovalDisabled = result == V2ConfigStore.StartupRepairResult.OsDisabled;
        }
        catch
        {
            _startupApprovalDisabled = false;
            _startupRepairPending = true;
            StartCredentialRetry();
            SetStatus("登录自启设置暂不可用，稍后自动重试");
        }

        RefreshStartupMenu();
    }

    private void ConnectNow(bool resetBackoff)
    {
        if (resetBackoff)
        {
            _reconnectAttempt = 0;
            CancelReconnect();
        }

        _ = TryConnectAsync();
    }

    private async Task TryConnectAsync()
    {
        if (Volatile.Read(ref _closing) != 0 || !_wantConnection || _password is null ||
            _joined || _joinInFlight)
        {
            return;
        }

        if (!TryStartCore())
        {
            ScheduleReconnect("核心未启动");
            return;
        }

        _joinInFlight = true;
        try
        {
            SetStatus("正在连接群组…");
            await _core.JoinAsync(_password);
        }
        catch
        {
            Ui(() =>
            {
                _joinInFlight = false;
                if (Volatile.Read(ref _closing) != 0 || !_wantConnection)
                {
                    return;
                }

                SetStatus("核心连接暂时失败；将稍后重试");
                ScheduleReconnect("连接失败");
            });
        }
    }

    private void ScheduleReconnect(string reason)
    {
        if (Volatile.Read(ref _closing) != 0 || !_wantConnection || _password is null ||
            _reconnectCts is not null)
        {
            return;
        }

        int index = Math.Min(_reconnectAttempt, ReconnectBackoff.Length - 1);
        TimeSpan delay = ReconnectBackoff[index];
        _reconnectAttempt = Math.Min(_reconnectAttempt + 1, ReconnectBackoff.Length - 1);
        CancellationTokenSource cancellation = new();
        _reconnectCts = cancellation;
        SetStatus($"{reason}；{Math.Max(1, (int)delay.TotalSeconds)} 秒后重试");
        _ = RetryAfterAsync(cancellation, delay);
    }

    private async Task RetryAfterAsync(CancellationTokenSource cancellation, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Ui(() =>
        {
            if (!ReferenceEquals(_reconnectCts, cancellation))
            {
                return;
            }

            _reconnectCts = null;
            cancellation.Dispose();
            _ = TryConnectAsync();
        });
    }

    private void CancelReconnect()
    {
        CancellationTokenSource? cancellation = _reconnectCts;
        _reconnectCts = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    private void OnClipboardChanged()
    {
        uint sequence = ClipboardBridge.Sequence;
        if (sequence == 0 || sequence == _lastSequence) return;
        _lastSequence = sequence;
        if (ClipboardBridge.IsOwnChange(Handle, sequence)) return;

        if (!_joined || !_core.IsRunning) return;
        long generation = Interlocked.Increment(ref _generation);
        Task invalidated = SendInvalidateAsync(generation);
        _lastCaptureSequence = sequence;
        BeginInvoke((Action)(async () =>
        {
            try { await invalidated; } catch { return; }
            CaptureAndPublish(generation, sequence);
        }));
    }

    private async void CaptureAndPublish(long generation, uint sequence)
    {
        if (Volatile.Read(ref _closing) != 0 || generation != Volatile.Read(ref _generation) ||
            sequence != ClipboardBridge.Sequence || sequence != _lastCaptureSequence || !_joined ||
            !_core.IsRunning) return;

        string staging;
        try { staging = V2ConfigStore.CreateStagingDirectory(); }
        catch { SetStatus("无法创建剪贴板临时目录；本次内容未发送"); return; }

        ClipboardPayload? payload = null;
        try
        {
            payload = ClipboardBridge.Capture(Handle, sequence, staging);
            if (payload is null || sequence != ClipboardBridge.Sequence ||
                generation != Volatile.Read(ref _generation))
            {
                V2ConfigStore.TryDeleteStagingDirectory(staging);
                return;
            }

            if (payload.StagingDirectory is not null)
            {
                lock (_staged)
                {
                    if (!_staged.TryGetValue(generation, out List<string>? dirs))
                        _staged[generation] = dirs = [];
                    dirs.Add(payload.StagingDirectory);
                }
            }
            else
            {
                // FileDrop entries are already real paths; the per-capture directory
                // was only created speculatively and contains no payload.
                V2ConfigStore.TryDeleteStagingDirectory(staging);
            }

            await _core.PublishAsync(generation, payload.Kind, payload.Paths);
        }
        catch (OperationCanceledException) { V2ConfigStore.TryDeleteStagingDirectory(staging); }
        catch { SetStatus("剪贴板内容未发送；请检查核心和网络"); }
        finally
        {
            if (payload is null) V2ConfigStore.TryDeleteStagingDirectory(staging);
        }
    }

    private async Task SendInvalidateAsync(long generation)
    {
        if (!_core.IsRunning) return;
        try { await _core.InvalidateAsync(generation); } catch { }
    }

    private void OnCoreStatus(CoreStatus status)
    {
        Ui(() =>
        {
            // Leave is an explicit local stop. A status already queued by the
            // old join attempt must not rejoin us or restart the retry loop.
            if (!_wantConnection && !string.Equals(status.State, "left", StringComparison.Ordinal))
            {
                return;
            }

            string message = string.IsNullOrWhiteSpace(status.Message)
                ? $"已连接 · {status.Peers} 台设备" : status.Message;
            bool joined = status.State == "joined" ||
                (status.State is null && status.Message.StartsWith("已加入群组", StringComparison.Ordinal));
            bool invalid = status.State == "invalid" ||
                (status.State is null && status.Message.Contains("请输入", StringComparison.Ordinal));
            bool retry = status.State == "retry" ||
                (status.State is null && IsJoinFailure(status.Message));

            if (joined)
            {
                // Each core join starts a fresh generation window at zero.
                Interlocked.Exchange(ref _generation, 0);
                _lastSequence = ClipboardBridge.Sequence;
                _joined = true;
                _joinInFlight = false;
                _reconnectAttempt = 0;
                CancelReconnect();
                if (_autoStartEnabled)
                {
                    RepairStartupPreference();
                }

                bool passwordPending = false;
                if (_pendingPassword is not null)
                {
                    try
                    {
                        V2ConfigStore.SavePassword(_pendingPassword);
                        _password = _pendingPassword;
                        _pendingPassword = null;
                    }
                    catch
                    {
                        passwordPending = true;
                        StartCredentialRetry();
                    }
                }

                _joinPending = _pendingPassword is not null;
                SetStatus(passwordPending ? "已加入群组，但密码暂未保存；稍后会继续重试" : message);
            }
            else if (invalid)
            {
                _joinInFlight = false;
                _joinPending = false;
                _joined = false;
                _wantConnection = false;
                SetStatus("已保存密码，但核心拒绝了登录参数；请从托盘重新输入");
            }
            else if (retry)
            {
                _joinInFlight = false;
                _joined = false;
                SetStatus(message);
                ScheduleReconnect("群组暂时不可用");
            }
            else if (status.State == "left")
            {
                _joinInFlight = false;
                _joined = false;
                if (!_wantConnection)
                {
                    SetStatus(message);
                }
            }
            else
            {
                SetStatus(message);
            }

            _leaveItem.Enabled = _joined || _joinPending || V2ConfigStore.HasPassword;
        });
    }

    private void OnCoreApply(CoreApply apply)
    {
        Ui(() =>
        {
            if (!_joined || apply.Generation != Volatile.Read(ref _generation) ||
                Volatile.Read(ref _closing) != 0) return;
            uint sequence = ClipboardBridge.Sequence;
            if (sequence == 0 || sequence != _lastSequence) return;
            if (!ClipboardBridge.TryApply(Handle, apply, sequence, out uint resultingSequence))
            {
                SetStatus("接收内容未写入本机剪贴板；剪贴板可能正被占用");
                return;
            }
            _lastSequence = resultingSequence;
            SetStatus(apply.Kind switch { "text" => "已接收文字", "images" => "已接收图片", _ => "已接收文件" });
        });
    }

    private void RetryPasswordPersistence()
    {
        if (_cleanupPending)
        {
            ClearLocalGroup();
            return;
        }
        if (_startupRepairPending) RepairStartupPreference();
        if (_savePreferencesPending) SaveCurrentPreference();
        if (_passwordReadPending)
        {
            RestoreSavedGroup(firstLaunch: false);
        }

        if (_pendingPassword is not null)
        {
            try
            {
                V2ConfigStore.SavePassword(_pendingPassword);
                _password = _pendingPassword;
                _pendingPassword = null;
                _joinPending = false;
                if (_autoStartEnabled)
                {
                    RepairStartupPreference();
                }

                SetStatus(_joined ? "密码已保存；群组同步正常" : "密码已保存；等待群组连接");
            }
            catch
            {
                // Keep the in-memory password and retry without prompting or
                // clearing an existing DPAPI file on a transient profile/ACL
                // failure.
            }
        }

        if (!_passwordReadPending && _pendingPassword is null && !_startupRepairPending && !_savePreferencesPending)
        {
            _passwordRetry.Stop();
        }
    }

    private void StartCredentialRetry()
    {
        if (!_passwordRetry.Enabled)
        {
            _passwordRetry.Start();
        }
    }

    private void OnCoreCaptured(CoreCaptured captured)
    {
        Ui(() =>
        {
            lock (_staged)
            {
                if (_staged.TryGetValue(captured.Generation, out List<string>? directories))
                {
                    foreach (string directory in directories) V2ConfigStore.TryDeleteStagingDirectory(directory);
                    _staged.Remove(captured.Generation);
                }
            }
        });
    }

    private void OnCoreError(string message) => Ui(() => SetStatus(message));

    private void OnCoreExited()
    {
        Ui(() =>
        {
            _joined = false;
            _joinInFlight = false;
            if (_wantConnection && _password is not null)
            {
                ScheduleReconnect("核心已退出");
            }
            else
            {
                SetStatus("核心已退出；网络同步已停止");
            }
        });
    }

    private void ShowJoinDialog()
    {
        if (Volatile.Read(ref _closing) != 0) return;
        using PasswordDialog dialog = new(_icon);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        string password = dialog.TakePassword();
        try { V2ConfigStore.ValidatePassword(password); }
        catch
        {
            MessageBox.Show(this, "密码必须为 1–128 个 UTF-8 字节，且不会自动去除空格。", "加入群组",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // A deliberate replacement supersedes any stale DPAPI read attempt or
        // previously unsaved entry; the newly entered value is authoritative.
        _passwordReadPending = false;
        _cleanupPending = false;
        _pendingPassword = null;
        _passwordRetry.Stop();
        V2ConfigStore.StartupPreference preference = V2ConfigStore.LoadStartupPreference();
        _autoStartEnabled = preference.ExplicitChoice ? preference.Enabled : true;
        bool persisted = false;
        try
        {
            // Persist immediately after a valid first entry. Core startup and
            // network discovery are deliberately not prerequisites for DPAPI.
            V2ConfigStore.SavePassword(password);
            persisted = true;
        }
        catch
        {
            // Keep the password in memory and retry locally; never force a new
            // prompt merely because the profile was temporarily unavailable.
        }

        _password = password;
        _pendingPassword = persisted ? null : password;
        if (!persisted)
        {
            StartCredentialRetry();
        }
        _joinPending = true;
        _joined = false;
        _wantConnection = true;
        _autoStartItem.Enabled = true;
        SaveCurrentPreference();
        RepairStartupPreference();
        SetStatus(persisted ? "密码已保存；正在连接群组…" : "密码暂未保存；正在连接群组…");
        ConnectNow(resetBackoff: true);
    }

    private void LeaveGroup()
    {
        if (!_joined && !_joinPending && !V2ConfigStore.HasPassword) return;
        _wantConnection = false;
        CancelReconnect();
        _joinInFlight = false;
        _joined = false;
        _joinPending = false;
        _pendingPassword = null;
        _passwordReadPending = false;
        _passwordRetry.Stop();
        Interlocked.Increment(ref _generation);
        _ = LeaveCoreAsync();
        _password = null;
        _autoStartEnabled = false;
        _startupApprovalDisabled = false;
        _startupRepairPending = false;
        _savePreferencesPending = false;
        ClearLocalGroup();
    }

    private void ClearLocalGroup()
    {
        bool preferenceSaved = true;
        try { V2ConfigStore.SaveLeftPreference(); }
        catch { preferenceSaved = false; }
        bool passwordForgotten = V2ConfigStore.ForgetPassword();
        bool startupRemoved = true;
        try { _ = V2ConfigStore.EnsureStartup(false); }
        catch { startupRemoved = false; }
        _cleanupPending = !preferenceSaved || !passwordForgotten || !startupRemoved;
        if (!_cleanupPending)
        {
            _passwordRetry.Stop();
            SetStatus("已退出群组；不会自动重新加入");
        }
        else
        {
            StartCredentialRetry();
            SetStatus("已退出群组；部分本机清理稍后重试");
        }
    }

    private async Task LeaveCoreAsync()
    {
        try { if (_core.IsRunning) await _core.LeaveAsync(); } catch { }
    }

    private void ToggleAutoStart()
    {
        _autoStartEnabled = _autoStartItem.Checked;
        SaveCurrentPreference();
        RepairStartupPreference();
        if (_savePreferencesPending || _startupRepairPending)
            SetStatus("登录自启设置暂不可用，稍后自动重试");
        else if (_startupApprovalDisabled)
            SetStatus("Windows 已禁用轻剪，请在系统启动应用中重新允许");
        else
            SetStatus(_autoStartEnabled ? "登录时自动启动已开启" : "登录时自动启动已关闭");
    }

    private void SaveCurrentPreference()
    {
        try
        {
            if (_wantConnection) V2ConfigStore.SaveJoinedPreference(_autoStartEnabled);
            else V2ConfigStore.SaveStartupPreference(_autoStartEnabled);
            _savePreferencesPending = false;
        }
        catch
        {
            _savePreferencesPending = true;
            StartCredentialRetry();
        }
    }

    private static bool IsJoinFailure(string message)
    {
        return message.Contains("无法启动", StringComparison.Ordinal) ||
            message.Contains("请输入", StringComparison.Ordinal) ||
            message.Contains("失败", StringComparison.Ordinal) ||
            message.Contains("错误", StringComparison.Ordinal);
    }

    private void ExitApplication()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        Close();
        Application.ExitThread();
    }

    private void DisposeResources()
    {
        Interlocked.Exchange(ref _closing, 1);
        _wantConnection = false;
        CancelReconnect();
        _passwordRetry.Stop();
        _passwordRetry.Dispose();
        try { ClipboardBridge.RemoveListener(Handle); } catch { }
        _sweep.Stop();
        _sweep.Dispose();
        lock (_staged)
        {
            foreach (string directory in _staged.Values.SelectMany(value => value))
                V2ConfigStore.TryDeleteStagingDirectory(directory);
            _staged.Clear();
        }

        _core.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        _icon.Dispose();
    }

    private void SweepStaging()
    {
        string[] keep;
        lock (_staged)
        {
            keep = _staged.Values.SelectMany(value => value).ToArray();
        }

        V2ConfigStore.SweepStaging(keep);
    }

    private void RefreshStartupMenu()
    {
        _autoStartItem.Checked = _autoStartEnabled;
        _autoStartItem.Enabled = _password is not null || V2ConfigStore.HasPassword;
        _autoStartItem.Text = _startupApprovalDisabled
            ? "登录时自动启动（Windows 已禁用）"
            : "登录时自动启动";
    }

    private void SetStatus(string status)
    {
        Ui(() =>
        {
            _statusItem.Text = status.Length > 120 ? status[..120] : status;
            string text = $"LightClip · {status}";
            _tray.Text = text.Length > 63 ? text[..63] : text;
            _leaveItem.Enabled = _joined || _joinPending || V2ConfigStore.HasPassword;
            RefreshStartupMenu();
        });
    }

    private void Ui(Action action)
    {
        if (Volatile.Read(ref _closing) != 0 || IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch (InvalidOperationException) { }
        }
        else action();
    }

    private static Icon LoadIcon()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "LightClip.ico");
            if (File.Exists(path)) { using Icon icon = new(path); return (Icon)icon.Clone(); }
        }
        catch { }
        return (Icon)SystemIcons.Application.Clone();
    }
}

internal sealed class PasswordDialog : Form
{
    private readonly TextBox _password = new();
    private string _value = string.Empty;

    public PasswordDialog(Icon ownerIcon)
    {
        Text = "加入 LightClip 群组";
        Icon = (Icon)ownerIcon.Clone();
        Font = new Font("Microsoft YaHei UI", 10);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(430, 190);
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        Controls.Add(new Label
        {
            Text = "输入共享密码（不会显示或写入日志）",
            Location = new Point(20, 20),
            Size = new Size(390, 28),
        });
        _password.SetBounds(20, 57, 390, 32);
        _password.UseSystemPasswordChar = true;
        _password.MaxLength = 128;
        _password.AccessibleName = "共享密码";
        Controls.Add(_password);
        Button join = new() { Text = "加入", Location = new Point(190, 120), Size = new Size(105, 35) };
        join.Click += (_, _) => AcceptPassword();
        Button cancel = new() { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(305, 120), Size = new Size(105, 35) };
        Controls.Add(join);
        Controls.Add(cancel);
        AcceptButton = join;
        CancelButton = cancel;
        FormClosed += (_, _) => _password.Clear();
    }

    public string TakePassword()
    {
        string value = _value;
        _value = string.Empty;
        return value;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _value = string.Empty;
            _password.Clear();
            Icon?.Dispose();
        }

        base.Dispose(disposing);
    }

    private void AcceptPassword()
    {
        try { V2ConfigStore.ValidatePassword(_password.Text); }
        catch
        {
            MessageBox.Show(this, "密码必须为 1–128 个 UTF-8 字节。", "密码格式",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _value = _password.Text;
        _password.Clear();
        DialogResult = DialogResult.OK;
    }
}
