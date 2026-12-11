// Точка входа Windows-версии. Настраивает UI-поток и создаёт главный интерфейс, которому передаётся
// управление циклом сообщений.

namespace BookForm;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        AppLog.Write("application.start", new { Version = typeof(Program).Assembly.GetName().Version?.ToString(), BaseDirectory = AppContext.BaseDirectory });
        Application.ThreadException += (_, e) =>
        {
            AppLog.Write("application.ui.exception", error: e.Exception);
            MessageBox.Show("Ошибка записана в лог: " + AppLog.FilePath, "BookAbout", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("application.fatal", error: e.ExceptionObject as Exception);
        if (args.Length == 1 && args[0] == "--verify-key-storage") { SecretStore.VerifyEncryption(); return; }
        using var form = new BookSettingsForm();
        var assembly = typeof(Program).Assembly;
        var version = System.Reflection.CustomAttributeExtensions
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(assembly)?.InformationalVersion;
        string[] versionParts = (version ?? assembly.GetName().Version?.ToString() ?? "локальная сборка").Split('+', 2);
        string build = versionParts.Length == 2 ? versionParts[0] + " · " + versionParts[1][..Math.Min(8, versionParts[1].Length)] : versionParts[0];
        form.Text += " — пересказ и научпоп · " + build;
        if (args is ["--resume-fiction"]) form.ResumeFictionOnStartup = true;
        if (args is ["--resume-theses"]) form.EnableThesisResumeOnStartup();
        if (args is ["--resume-saved", var bookId] && bookId.Length == 64 && bookId.All(Uri.IsHexDigit))
            form.ResumeSavedBookOnStartup(bookId.ToLowerInvariant());
        if (args.Length >= 2 && args[0] == "--preview")
        {
            if (args.Length >= 3) form.SelectPreviewProvider(args[2]);
            form.Show();
            Application.DoEvents();
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
            bitmap.Save(args[1]);
            return;
        }
        if (!args.Contains("--diagnostics")) form.EnableMelloWorkspace();
        if (args is [var package] && ThesisPackage.Matches(package))
            form.Shown += async (_, _) => await form.OpenThesisFileAsync(package);
        Application.Run(form);
        AppLog.Write("application.stop");
    }
}


