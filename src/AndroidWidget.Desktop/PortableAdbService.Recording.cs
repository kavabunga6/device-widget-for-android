using System.Diagnostics;

namespace AndroidWidget.Desktop;

internal sealed partial class PortableAdbService
{
    private readonly Dictionary<string, ActiveRecording> _recordings = new(StringComparer.Ordinal);
    private readonly object _recordingGate = new();
    public event EventHandler<PortableRecordingEnded>? RecordingEnded;

    public PortableCommandResult StartScrcpy(PortableAdbDevice device, string? recordingPath = null,
        string preset = "Balanced")
    {
        if (!IsValidSerial(device.Serial)) return new(1, "", "Некорректный serial устройства.");
        try
        {
            if (recordingPath is not null && IsRecording(device.Key))
                return new(1, "", "Запись уже идёт.");
            var tool = _tools.Scrcpy;
            var info = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.IsPathRooted(tool)) info.WorkingDirectory = Path.GetDirectoryName(tool);
            info.Environment["ADB"] = _tools.Adb;
            info.ArgumentList.Add("--serial");
            info.ArgumentList.Add(device.Serial);
            foreach (var argument in PresetArguments(preset)) info.ArgumentList.Add(argument);
            if (recordingPath is not null)
            {
                if (Path.Exists(recordingPath)) return new(1, "", "Файл с таким именем уже существует.");
                info.ArgumentList.Add($"--record={Path.GetFullPath(recordingPath)}");
            }
            if (recordingPath is null)
            {
                using var mirror = Process.Start(info);
                return mirror is null ? new(1, "", "Не удалось запустить scrcpy.") : new(0, "scrcpy запущен", "");
            }

            var process = new Process { StartInfo = info };
            var recording = new ActiveRecording(device, recordingPath, process);
            try
            {
                lock (_recordingGate)
                {
                    if (!_recordings.TryAdd(device.Key, recording))
                        throw new InvalidOperationException("Запись уже идёт.");
                    process.Exited += (_, _) => CompleteRecording(recording);
                    process.EnableRaisingEvents = true;
                    if (!process.Start()) throw new IOException("Не удалось запустить scrcpy.");
                    if (process.HasExited) _ = Task.Run(() => CompleteRecording(recording));
                }
            }
            catch
            {
                lock (_recordingGate)
                    if (_recordings.GetValueOrDefault(device.Key) == recording) _recordings.Remove(device.Key);
                process.Dispose();
                throw;
            }
            return new(0, recordingPath, "");
        }
        catch (Exception ex) { return new(1, "", $"Не удалось запустить scrcpy. {ex.Message}"); }
    }

    public bool IsRecording(string key)
    {
        lock (_recordingGate) return _recordings.ContainsKey(key);
    }

    public Task<PortableCommandResult> StopRecordingAsync(string key)
    {
        lock (_recordingGate)
        {
            if (!_recordings.TryGetValue(key, out var recording))
                return Task.FromResult(new PortableCommandResult(1, "", "Запись уже завершена."));
            return recording.Stop ??= Task.Run(() => StopAsync(recording));
        }
    }

    private async Task<PortableCommandResult> StopAsync(ActiveRecording recording)
    {
        try
        {
            lock (_recordingGate)
            {
                if (!recording.Completed && !recording.Process.HasExited)
                {
                    if (OperatingSystem.IsWindows()) recording.Process.CloseMainWindow();
                    else if (Interrupt(recording.Process.Id, 2) != 0 && !recording.Process.HasExited)
                        Trace.WriteLine("scrcpy did not accept SIGINT");
                }
            }
            try { return await recording.Result.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (TimeoutException)
            {
                lock (_recordingGate)
                {
                    if (!recording.Completed && !recording.Process.HasExited)
                    {
                        recording.Interrupted = true;
                        recording.Process.Kill(entireProcessTree: false);
                    }
                }
                return await recording.Result.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch (Exception ex)
        {
            lock (_recordingGate) recording.Stop = null;
            return new(1, "", $"Не удалось подтвердить остановку записи. {ex.Message}");
        }
    }

    private void CompleteRecording(ActiveRecording recording)
    {
        lock (_recordingGate)
        {
            if (recording.Completed) return;
            recording.Completed = true;
            _recordings.Remove(recording.Device.Key);
        }

        bool saved = false;
        try
        {
            var file = new FileInfo(recording.OutputPath);
            saved = !recording.Interrupted && recording.Process.ExitCode == 0 && file.Exists && file.Length > 0;
        }
        catch (Exception ex) { Trace.WriteLine($"Recording status: {ex.GetType().Name}"); }
        finally { recording.Process.Dispose(); }

        var error = recording.Interrupted ? "Запись прервана. Видео может быть неполным."
            : "Не удалось подтвердить сохранение видео.";
        recording.Result.TrySetResult(saved ? new(0, recording.OutputPath, "") : new(1, "", error));
        RecordingEnded?.Invoke(this, new(recording.Device, recording.OutputPath, saved, saved ? null : error));
    }

    public async Task StopRecordingsAsync()
    {
        string[] keys;
        lock (_recordingGate) keys = _recordings.Keys.ToArray();
        await Task.WhenAll(keys.Select(StopRecordingAsync));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Interrupt(int pid, int signal);

    private sealed class ActiveRecording(PortableAdbDevice device, string outputPath, Process process)
    {
        public PortableAdbDevice Device { get; } = device;
        public string OutputPath { get; } = outputPath;
        public Process Process { get; } = process;
        public TaskCompletionSource<PortableCommandResult> Result { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<PortableCommandResult>? Stop { get; set; }
        public bool Interrupted { get; set; }
        public bool Completed { get; set; }
    }
}
