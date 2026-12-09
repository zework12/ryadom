using System.Collections.Specialized;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows;
using Ryadom.Live;

namespace Ryadom.Shared;

/// <summary>
/// Файлы между компьютерами. Отправитель шлёт партию: каждый файл отдельным
/// потоком с атрибутами batch / index / count; папки уходят архивом .zip.
/// Получатель кладёт всё в «Загрузки\Рядом», а когда партия пришла целиком —
/// кладёт файлы в буфер обмена (вставляются Ctrl+V) и показывает в Проводнике.
/// </summary>
public sealed class FileTransfer
{
    private readonly LiveRoom _room;
    private readonly Func<string?> _peer;
    private readonly Action<string, int> _notify;
    private readonly Dictionary<string, Batch> _batches = new();
    private long _nextBatch;

    /// <param name="peer">С кем меняемся файлами сейчас (чужие потоки отклоняются).</param>
    /// <param name="notify">Сообщение и сколько мс его держать; вызывается в потоке окна.</param>
    public FileTransfer(LiveRoom room, Func<string?> peer, Action<string, int> notify)
    {
        _room = room;
        _peer = peer;
        _notify = notify;
        _room.FileReceived += OnFile;
    }

    public void Detach() => _room.FileReceived -= OnFile;

    private sealed class Batch
    {
        public int Count;
        public int Done;
        public long Bytes;
        public readonly List<string> Saved = [];
        public readonly List<string> Failed = [];
    }

    // ── Отправка ───────────────────────────────────────────────

    /// <summary>Отправить файлы и папки. Возвращает, сколько ушло.</summary>
    public async Task<int> SendAsync(IReadOnlyList<string> paths)
    {
        var to = _peer() ?? throw new InvalidOperationException("Не с кем меняться файлами");
        var batch = $"{Environment.ProcessId}-{Interlocked.Increment(ref _nextBatch)}";
        var sent = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            var source = paths[i];
            string? temp = null;
            try
            {
                var file = source;
                var name = Path.GetFileName(source.TrimEnd('\\', '/'));
                if (Directory.Exists(source))
                {
                    temp = Path.Combine(Path.GetTempPath(), $"ryadom-{Guid.NewGuid():N}.zip");
                    await Task.Run(() => ZipFile.CreateFromDirectory(source, temp, CompressionLevel.Fastest, includeBaseDirectory: true));
                    file = temp;
                    name = (string.IsNullOrEmpty(name) ? "Папка" : name) + ".zip";
                }
                await _room.SendFileAsync(file, name, to, new Dictionary<string, string>
                {
                    ["batch"] = batch,
                    ["index"] = i.ToString(),
                    ["count"] = paths.Count.ToString(),
                });
                sent++;
            }
            catch (Exception error)
            {
                Log.Warn($"Файл «{source}» не ушёл: {error.Message}");
            }
            finally
            {
                if (temp is not null) try { File.Delete(temp); } catch (IOException) { }
            }
        }
        Log.Info($"Отправлено файлов: {sent} из {paths.Count}");
        return sent;
    }

    // ── Приём ──────────────────────────────────────────────────

    private void OnFile(string from, IncomingFile file)
    {
        if (from != _peer())
        {
            file.Dispose();
            return;
        }
        _ = ReceiveAsync(file);
    }

    private async Task ReceiveAsync(IncomingFile file)
    {
        var key = file.Attributes.GetValueOrDefault("batch") ?? Guid.NewGuid().ToString("N");
        var count = int.TryParse(file.Attributes.GetValueOrDefault("count"), out var c) && c is > 0 and < 100_000 ? c : 1;
        Batch batch;
        lock (_batches)
        {
            if (!_batches.TryGetValue(key, out batch!)) _batches[key] = batch = new Batch { Count = count };
            if (file.Length > 0) batch.Bytes += file.Length;
        }
        Ui(() => _notify(count == 1
            ? $"Принимаю «{file.Name}»{SizeSuffix(file.Length)}…"
            : $"Принимаю файлы: {count}…", 600_000));

        string? saved = null;
        try
        {
            var folder = ReceiveFolder();
            var name = SafeName(file.Name);
            // Имя занимаем сразу: два файла с одним именем не попадут в одно место.
            var target = Reserve(folder, name);
            try { saved = await file.SaveAsync(folder, Path.GetFileName(target)); }
            finally { lock (Reserved) Reserved.Remove(target); }
        }
        catch (Exception error)
        {
            Log.Warn($"Файл «{file.Name}» не принят: {error.Message}");
        }

        bool finished;
        lock (_batches)
        {
            if (saved is not null) batch.Saved.Add(saved);
            else batch.Failed.Add(file.Name);
            batch.Done++;
            finished = batch.Done >= batch.Count;
            if (finished) _batches.Remove(key);
        }
        if (finished) Ui(() => Finish(batch));
    }

    private void Finish(Batch batch)
    {
        if (batch.Saved.Count == 0)
        {
            _notify("Файлы не пришли: связь оборвалась или не хватило места на диске", 6000);
            return;
        }
        PutOnClipboard(batch.Saved);
        ShowInExplorer(batch.Saved[0]);
        var what = batch.Saved.Count == 1 ? $"«{Path.GetFileName(batch.Saved[0])}»" : $"Файлы ({batch.Saved.Count})";
        var tail = batch.Failed.Count > 0 ? $"; не пришло: {batch.Failed.Count}" : "";
        _notify($"{what} в «Загрузках», папка «Рядом» — и в буфере обмена{tail}", 6000);
        Log.Info($"Принято файлов: {batch.Saved.Count}, не пришло: {batch.Failed.Count}, {batch.Bytes} байт");
    }

    private static void Ui(Action action) => Application.Current?.Dispatcher.BeginInvoke(action);

    // ── Общее ──────────────────────────────────────────────────

    /// <summary>Файлы и папки, скопированные в Проводнике (Ctrl+C). Только из потока окна.</summary>
    public static IReadOnlyList<string> ClipboardFiles()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Clipboard.ContainsFileDropList()) return [];
                return Clipboard.GetFileDropList().Cast<string>().Where(p => File.Exists(p) || Directory.Exists(p)).ToList();
            }
            catch (COMException) { Thread.Sleep(30); }
            catch (ExternalException) { Thread.Sleep(30); }
        }
        return [];
    }

    public static void PutOnClipboard(IEnumerable<string> paths)
    {
        var list = new StringCollection();
        foreach (var path in paths) list.Add(path);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetFileDropList(list);
                return;
            }
            catch (COMException) { Thread.Sleep(30); }
            catch (ExternalException) { Thread.Sleep(30); }
        }
    }

    public static void ShowInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch (Exception error) { Log.Warn($"Проводник не открылся: {error.Message}"); }
    }

    public static string ReceiveFolder()
    {
        var downloads = KnownDownloads() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var folder = Path.Combine(downloads, "Рядом");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static string? KnownDownloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out var p) != 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    private static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('/', '\\'));
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        name = name.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(name) ? "Файл" : name;
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase);

    private static string Reserve(string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        lock (Reserved)
        {
            var path = Path.Combine(folder, name);
            for (var n = 2; File.Exists(path) || Directory.Exists(path) || Reserved.Contains(path); n++)
                path = Path.Combine(folder, $"{stem} ({n}){ext}");
            Reserved.Add(path);
            return path;
        }
    }

    public static long TotalSize(IEnumerable<string> paths)
    {
        long total = 0;
        foreach (var path in paths)
        {
            try
            {
                total += File.Exists(path)
                    ? new FileInfo(path).Length
                    : new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return total;
    }

    public static string SizeText(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Б",
        < 1024 * 1024 => $"{bytes / 1024.0:0} КБ",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} МБ",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} ГБ",
    };

    /// <summary>«„отчёт.pdf“, 2,1 МБ» или «файлов: 3, 120 МБ».</summary>
    public static string Describe(IReadOnlyList<string> paths)
    {
        var size = SizeText(TotalSize(paths));
        return paths.Count == 1 ? $"«{Path.GetFileName(paths[0].TrimEnd('\\', '/'))}», {size}" : $"файлов: {paths.Count}, {size}";
    }

    private static string SizeSuffix(long bytes) => bytes > 0 ? $", {SizeText(bytes)}" : "";
}
