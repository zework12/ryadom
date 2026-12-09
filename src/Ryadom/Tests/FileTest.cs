using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Ryadom.Live;
using Ryadom.Net;
using Ryadom.Shared;

namespace Ryadom.Tests;

/// <summary>
/// Передача файлов через настоящий сервер, обе стороны в одном процессе:
/// `Ryadom.exe --filetest out.txt [МБ]`. Помощник шлёт маленький и большой файл,
/// человек сохраняет во временную папку; сверяются SHA-256 и скорость.
/// </summary>
public static class FileTest
{
    public static async Task<int> RunAsync(string[] args)
    {
        var i = Array.IndexOf(args, "--filetest");
        var output = args[i + 1];
        var megabytes = i + 2 < args.Length ? int.Parse(args[i + 2]) : 20;
        var report = new StringBuilder();
        void Say(string line) { report.AppendLine(line); Log.Info("filetest: " + line); }
        var work = Path.Combine(Path.GetTempPath(), "ryadom-filetest-" + Guid.NewGuid().ToString("N")[..8]);
        var inbox = Path.Combine(work, "in");
        Directory.CreateDirectory(inbox);
        var ct = new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token;
        try
        {
            var small = Path.Combine(work, "заметка.txt");
            await File.WriteAllTextAsync(small, "Проверка передачи файла\n", ct);
            var big = Path.Combine(work, "big.bin");
            var bytes = new byte[megabytes * 1024 * 1024];
            Random.Shared.NextBytes(bytes);
            await File.WriteAllBytesAsync(big, bytes, ct);

            var grant = await Api.HostAsync("filetest", ct);
            await using var host = await Connector.ConnectAsync(grant.Urls, grant.Token, subscribe: false, ct);
            var join = await Api.JoinAsync(grant.Code, "filetest-viewer", ct);
            await using var viewer = await Connector.ConnectAsync(join.Urls, join.Token, subscribe: true, ct);
            Say("обе стороны в комнате");

            var saved = new List<Task<string>>();
            var opened = new List<string>();
            host.FileReceived += (from, file) =>
            {
                lock (opened) opened.Add($"{file.Name} {file.Length} от {from}, партия {file.Attributes.GetValueOrDefault("batch")} {file.Attributes.GetValueOrDefault("index")}/{file.Attributes.GetValueOrDefault("count")}");
                lock (saved) saved.Add(file.SaveAsync(inbox, "получено-" + file.Name));
            };

            var clock = Stopwatch.StartNew();
            var attrs = new Dictionary<string, string> { ["batch"] = "t1", ["index"] = "0", ["count"] = "2" };
            await viewer.SendFileAsync(small, Path.GetFileName(small), "host", attrs, ct);
            attrs["index"] = "1";
            await viewer.SendFileAsync(big, "big.bin", "host", attrs, ct);
            Say($"отправка заняла {clock.ElapsedMilliseconds} мс");
            for (var wait = 0; wait < 600 && saved.Count < 2; wait++) await Task.Delay(100, ct);
            Task<string>[] pending;
            lock (saved) pending = saved.ToArray();
            var paths = await Task.WhenAll(pending);
            Say($"приём закончен через {clock.ElapsedMilliseconds} мс = {megabytes * 1000.0 / clock.ElapsedMilliseconds:F1} МБ/с");
            lock (opened) foreach (var line in opened) Say("пришёл поток: " + line);
            var ok = true;
            foreach (var (source, got) in new[] { (small, paths.First(p => p.EndsWith(".txt"))), (big, paths.First(p => p.EndsWith(".bin"))) })
            {
                var same = Hash(source) == Hash(got);
                ok &= same;
                Say($"{Path.GetFileName(got)}: {new FileInfo(got).Length} байт, {(same ? "совпадает" : "НЕ СОВПАДАЕТ")}");
            }
            Say(ok ? "ИТОГ: всё сошлось" : "ИТОГ: ошибка");
            await File.WriteAllTextAsync(output, report.ToString());
            return ok ? 0 : 1;
        }
        catch (Exception error)
        {
            Say("ОШИБКА: " + error);
            await File.WriteAllTextAsync(output, report.ToString());
            return 1;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch (IOException) { }
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
