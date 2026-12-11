// Запускает внешние конвертеры и управляет их временными файлами. Публикация результата отделена от
// выполнения процесса, который может закончиться ошибкой.

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BookForm;

internal static partial class BookConverters
{
    private static void Publish(string source, string destination, CancellationToken token)
    {
        if (new FileInfo(source).Length == 0) throw new InvalidDataException("Конвертер создал пустой файл.");
        token.ThrowIfCancellationRequested();
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".bookabout-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.Copy(source, temporary);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static void Run(string tool, string[] args, string directory, CancellationToken token) =>
        RunProcess(tool, args, directory, token).GetAwaiter().GetResult();

    // Дочитывает вывод внешней программы и учитывает код завершения. Диагностика ограничена по длине,
    // чтобы ошибка утилиты не заполнила весь интерфейс.
    private static async Task RunProcess(string tool, string[] args, string directory, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = FindTool(tool), WorkingDirectory = directory, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception e) { throw new IOException($"Не удалось запустить {tool}: {e.Message}", e); }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(error, output).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            throw new IOException($"{tool}: превышено время преобразования документа.");
        }
        if (process.ExitCode == 0) return;
        string detail = error.Result.Trim();
        if (detail.Length == 0) detail = output.Result.Trim();
        if (detail.Length > 1200) detail = detail[..1200];
        throw new InvalidDataException($"{tool} завершился с кодом {process.ExitCode}. {detail}");
    }

    private static string FindTool(string tool)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var system32 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string?[] search = [Environment.GetEnvironmentVariable("BOOKABOUT_CONVERTER_DIR"), AppContext.BaseDirectory,
            Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine),
            Path.Combine(local, "Microsoft", "WinGet", "Links"), Path.Combine(local, "Pandoc"), Path.Combine(system, "Pandoc"),
            Path.Combine(system, "DjVuLibre"), Path.Combine(system32, "DjVuLibre"), Path.Combine(system, "DjVuLibre DjView"), Path.Combine(system32, "DjVuLibre DjView")];
        foreach (string entry in search.SelectMany(value => (value ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)))
        {
            string dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (!Path.IsPathFullyQualified(dir)) continue;
            string path = Path.Combine(dir, tool + ".exe");
            if (File.Exists(path)) return path;
        }
        string package = tool switch
        {
            "pandoc" => "JohnMacFarlane.Pandoc",
            "typst" => "Typst.Typst",
            "pdftotext" or "pdftoppm" => "oschwartz10612.Poppler",
            _ => "DjVuLibre.DjView"
        };
        throw new IOException($"Не найден {tool}. Установите пакет {package} и перезапустите BookAbout, либо укажите папку BOOKABOUT_CONVERTER_DIR.");
    }

    private sealed class ConversionFolder : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("BookAbout-convert-");
        internal string Path => folder.FullName;
        internal string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            try { folder.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
