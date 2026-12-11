// Открывает историю попыток и результаты тезисов в ридере. Контроль состоит в восстановлении
// конкретной попытки, её материалов и переходов.

using System.Reflection;
using BookForm;

internal static class ThesisAttemptChecks
{
    internal static Task Run(string root, string bookPath)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Environment.SetEnvironmentVariable("BOOKABOUT_DATA_ROOT", root);
            using var http = new HttpClient(new NoRequests());
            using var form = new BookSettingsForm(false, http);
            T Field<T>(string name) => (T)typeof(BookSettingsForm).GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
            form.Shown += async (_, _) =>
            {
                try
                {
                    await form.LoadBookAsync(bookPath);
                    var tabs = Field<TabControl>("mainTabs");
                    tabs.SelectedTab = Field<TabPage>("boundaryPage");
                    Field<ComboBox>("thesisMethod").SelectedIndex = 1;
                    Field<ComboBox>("thesisProvider").SelectedIndex = 1;
                    Field<NumericUpDown>("graphFragmentSize").Value = 2000;
                    var process = Field<Button>("thesisProcess");
                    for (int i = 0; i < 2; i++)
                    {
                        Require(process.CanSelect, "Обработка недоступна.");
                        process.PerformClick();
                        await WaitFor(() => Field<CancellationTokenSource?>("thesisBatchRun") == null);
                    }
                    var history = LibraryCatalog.LoadIndex(root);
                    var attempts = history.Variants.Where(LibraryCatalog.IsThesisAttempt).ToArray();
                    Require(attempts.Length == 2 && attempts.All(v => v.Status == "Готов" &&
                        v.Stages.Single().Model == "GigaChat-3-Ultra"),
                        "Повторная обработка не сохранила две готовые попытки с выбранной моделью.");
                    var first = Fb2Export.Ensure(root, attempts[0]);
                    var second = Fb2Export.Ensure(root, attempts[1]);
                    Require(first.RetellingPath != second.RetellingPath &&
                        File.ReadAllText(first.RetellingPath) == File.ReadAllText(second.RetellingPath),
                        "История не сохранила два независимых снимка.");

                    var previous = LibraryCatalog.BeginThesisAttempt(root, attempts[0].BookId, false,
                        new("writing", "Тезисы", "LM Studio", "local-test"), "Доля книги от начала: 100 %.");
                    LibraryCatalog.SaveThesisAttempt(root, previous, previous.Stages[0], "Остановлена", "Правка");
                    tabs.SelectedTab = Field<TabPage>("libraryPage");
                    await WaitFor(() => !Field<bool>("refreshingLibrary"));
                    var rows = Field<DataGridView>("libraryVariants").Rows.Cast<DataGridViewRow>().ToArray();
                    Require(rows.Length == 3, "Библиотека скрыла попытку.");
                    var grid = Field<DataGridView>("libraryVariants");
                    var open = Field<Button>("libraryOpenText");
                    var readers = Field<List<RetellsMello.Fb2Reader.TwoPages.MainWindow>>("readerWindows");
                    foreach (var row in rows)
                    {
                        grid.CurrentCell = row.Cells[0];
                        if (((LibraryVariant)row.Tag!).Status == "Остановлена")
                        {
                            Require(!open.Enabled, "Открывается попытка без результата.");
                            continue;
                        }
                        Require(open.CanSelect, "Готовый результат недоступен.");
                        open.PerformClick();
                        await WaitFor(() => !Field<bool>("openingReader"));
                    }
                    Require(readers.Count == 2, "Оба сохранённых варианта должны открываться в ридере.");
                    foreach (var reader in readers.ToArray()) reader.Close();

                    string entry = Path.Combine(root, "library", "variants", attempts[0].Id + ".json");
                    File.Delete(entry);
                    Require(LibraryCatalog.Scan(root).Variants.Any(v => v.Id == attempts[0].Id),
                        "Восстановление библиотеки потеряло попытку.");
                    LibraryCatalog.DeleteVariant(root, attempts[0].Id);
                    Require(!LibraryCatalog.Scan(root).Variants.Any(v => v.Id == attempts[0].Id)
                        && File.Exists(second.RetellingPath), "Удаление затронуло соседнюю попытку.");
                }
                catch (Exception error) { done.SetException(error); }
                finally { form.Close(); }
            };
            try
            {
                Application.Run(form);
                done.TrySetResult();
            }
            catch (Exception error) { done.TrySetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(45));
    }

    private static async Task WaitFor(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(15, deadline.Token);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            throw new InvalidOperationException("Проверка должна использовать сохранённые данные.");
    }
}
