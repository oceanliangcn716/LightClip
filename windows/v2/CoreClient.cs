using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LightClip.V2;

internal sealed record CoreStatus(int Peers, string Message, string? State);

internal sealed record CoreApply(string Id, long Generation, string Kind, string[] Paths);

internal sealed record CoreCaptured(long Generation);

internal sealed class CoreClient : IDisposable
{
    private const int MaximumOutputPaths = 50_000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DictionaryKeyPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly string _corePath;
    private readonly CancellationTokenSource _stop = new();
    private Process? _process;
    private StreamWriter? _input;
    private Task? _stdout;
    private Task? _stderr;
    private int _disposed;

    public CoreClient(string? corePath = null)
    {
        _corePath = corePath ?? Path.Combine(AppContext.BaseDirectory, "LightClipCore.exe");
    }

    public event Action<CoreStatus>? Status;
    public event Action<CoreApply>? Apply;
    public event Action<CoreCaptured>? Captured;
    public event Action? Exited;
    public event Action<string>? Error;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_process is { HasExited: false })
            {
                return;
            }

            if (!File.Exists(_corePath))
            {
                throw new FileNotFoundException("LightClipCore.exe is missing from the application directory.", _corePath);
            }

            ProcessStartInfo startInfo = new()
            {
                FileName = _corePath,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false, true),
                StandardErrorEncoding = new UTF8Encoding(false, false),
            };
            startInfo.Environment["LIGHTCLIP_DATA"] = V2ConfigStore.Root;
            Process process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
            process.Exited += (_, _) => OnProcessExited(process);
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("LightClipCore.exe could not be started.");
            }

            _process = process;
            _input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), 4096, leaveOpen: false)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            _stdout = ReadOutputAsync(process.StandardOutput, _stop.Token);
            _stderr = DrainErrorAsync(process.StandardError, _stop.Token);
        }
    }

    public Task JoinAsync(string password, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(password);
        return SendAsync(new JoinCommand("join", password), cancellationToken);
    }

    public Task LeaveAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync(new OperationCommand("leave"), cancellationToken);
    }

    public Task InvalidateAsync(long generation, CancellationToken cancellationToken = default)
    {
        return SendAsync(new InvalidateCommand("invalidate", generation), cancellationToken);
    }

    public Task PublishAsync(long generation, string kind, IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (kind is not ("text" or "images" or "files"))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (paths.Count is < 1 or > MaximumOutputPaths || paths.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException("Clipboard payload paths are invalid.", nameof(paths));
        }

        string[] absolutePaths = paths.Select(path => Path.GetFullPath(path)).ToArray();
        return SendAsync(new PublishCommand("publish", generation, kind, absolutePaths), cancellationToken);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // Give the core one short chance to stop networking cleanly. The process is
        // still force-closed below, so UI shutdown never depends on a peer response.
        if (IsRunning)
        {
            try
            {
                SendAsync(new OperationCommand("leave"), CancellationToken.None).Wait(TimeSpan.FromMilliseconds(250));
            }
            catch
            {
                // Shutdown must remain best effort.
            }
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        Process? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
            try
            {
                _input?.Dispose();
            }
            catch
            {
            }

            _input = null;
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        _writeGate.Dispose();
        _stop.Dispose();
    }

    private async Task SendAsync(object command, CancellationToken cancellationToken)
    {
        Start();
        string line = JsonSerializer.Serialize(command, command.GetType(), JsonOptions);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            StreamWriter input;
            lock (_gate)
            {
                input = _input ?? throw new IOException("LightClipCore input is closed.");
            }

            await input.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadOutputAsync(StreamReader output, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await output.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                ParseOutput(line);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (DecoderFallbackException)
        {
            Error?.Invoke("核心输出不是有效 UTF-8。");
        }
        catch (IOException)
        {
        }
        catch
        {
            Error?.Invoke("核心输出读取失败。");
        }
    }

    private static async Task DrainErrorAsync(StreamReader error, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && await error.ReadLineAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                // Never surface stderr: a future core must not accidentally disclose
                // a password, file path, or packet detail in the tray UI.
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
        }
    }

    private void ParseOutput(string line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (!root.TryGetProperty("event", out JsonElement eventElement) ||
                eventElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (eventElement.GetString())
            {
                case "status":
                    int peers = root.TryGetProperty("peers", out JsonElement peersElement) &&
                        peersElement.TryGetInt32(out int parsedPeers) ? Math.Max(0, parsedPeers) : 0;
                    string message = root.TryGetProperty("message", out JsonElement messageElement) &&
                        messageElement.ValueKind == JsonValueKind.String ? messageElement.GetString() ?? string.Empty : string.Empty;
                    string? state = root.TryGetProperty("state", out JsonElement stateElement) &&
                        stateElement.ValueKind == JsonValueKind.String ? stateElement.GetString() : null;
                    Status?.Invoke(new CoreStatus(peers, message, state));
                    break;

                case "apply":
                    if (!TryReadApply(root, out CoreApply? apply) || apply is null)
                    {
                        Error?.Invoke("核心返回的剪贴板数据无效。");
                        return;
                    }

                    Apply?.Invoke(apply);
                    break;

                case "captured":
                    if (root.TryGetProperty("generation", out JsonElement capturedGeneration) &&
                        capturedGeneration.TryGetInt64(out long generation))
                    {
                        Captured?.Invoke(new CoreCaptured(generation));
                    }

                    break;
            }
        }
        catch (JsonException)
        {
            Error?.Invoke("核心返回了无法解析的消息。");
        }
        catch (InvalidOperationException)
        {
            Error?.Invoke("核心返回的数据类型无效。");
        }
    }

    private static bool TryReadApply(JsonElement root, out CoreApply? apply)
    {
        apply = null;
        if (!root.TryGetProperty("id", out JsonElement idElement) ||
            idElement.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("generation", out JsonElement generationElement) ||
            !generationElement.TryGetInt64(out long generation) ||
            !root.TryGetProperty("kind", out JsonElement kindElement) ||
            kindElement.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("paths", out JsonElement pathsElement) ||
            pathsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        string kind = kindElement.GetString() ?? string.Empty;
        if (kind is not ("text" or "images" or "files"))
        {
            return false;
        }

        List<string> paths = [];
        foreach (JsonElement pathElement in pathsElement.EnumerateArray())
        {
            if (pathElement.ValueKind != JsonValueKind.String || paths.Count >= MaximumOutputPaths)
            {
                return false;
            }

            string path = pathElement.GetString() ?? string.Empty;
            if (!Path.IsPathFullyQualified(path))
            {
                return false;
            }

            paths.Add(path);
        }

        if (paths.Count == 0)
        {
            return false;
        }

        apply = new CoreApply(idElement.GetString() ?? string.Empty, generation, kind, paths.ToArray());
        return true;
    }

    private void OnProcessExited(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process))
            {
                return;
            }
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            Error?.Invoke("核心已退出，网络同步已停止。");
            Exited?.Invoke();
        }
    }

    private sealed record OperationCommand(string Op);
    private sealed record JoinCommand(string Op, string Password);
    private sealed record InvalidateCommand(string Op, long Generation);
    private sealed record PublishCommand(string Op, long Generation, string Kind, string[] Paths);
}
