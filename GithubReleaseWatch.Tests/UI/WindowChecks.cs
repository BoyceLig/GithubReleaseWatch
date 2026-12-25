using System.IO;
using System.Reflection;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using static GithubReleaseWatch.Tests.Program;

namespace GithubReleaseWatch.Tests;

internal static class WindowChecks
{
    private static Task Refresh(MainWindow window, RepoViewModel vm) =>
        (Task)typeof(MainWindow).GetMethod("RefreshRepoAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [vm])!;

    internal static async Task RunAsync()
    {
        // This is the test executable's output directory, never the installed app's config.
        ConfigStore.Save(new() { RefreshOnStartup = false }, Path.Combine(AppContext.BaseDirectory, "config.json"));
        Test("Moved XAML views load their embedded icons and about image", () =>
        {
            System.Windows.Window[] windows = [new MainWindow(), new AddRepoWindow(),
                new EditRepoWindow("https://github.com/a/b", "1.0"), new SettingsWindow(new(), "", false, false),
                new AboutWindow(), new HelpWindow(), new InputDialog("Test", "Prompt")];
            try
            {
                foreach (var window in windows)
                    Check(window.Icon != null && window.Icon.Width > 0, $"{window.GetType().Name} icon");
                var about = windows.OfType<AboutWindow>().Single();
                Check(about.ImgIcon.Source != null && about.ImgIcon.Visibility == System.Windows.Visibility.Visible,
                    "about image fallback after resource move");
            }
            finally { foreach (var window in windows) window.Close(); }
        });
        Test("Shared repository editor preserves add/edit labels and initial values", () =>
        {
            var add = new AddRepoWindow();
            var edit = new EditRepoWindow("https://github.com/a/b", "v1.0");
            try
            {
                Check(add.Title == "添加仓库" && (string)add.ConfirmButton.Content == "添加", "add labels");
                Check(edit.Title == "编辑仓库" && (string)edit.ConfirmButton.Content == "保存" &&
                    edit.TxtUrl.Text == "https://github.com/a/b" && edit.TxtVersion.Text == "v1.0", "edit values");
                Check(Version.TryParse(AppInfo.Version.Split('-')[0], out var version) && version.Build >= 0,
                    "application version metadata");
            }
            finally { add.Close(); edit.Close(); }
        });
        Test("Settings edits do not apply global network configuration before Save", () =>
        {
            var handler = new FakeHandler(_ => Task.FromResult(FakeHandler.Json("[]")));
            FakeHandler.Apply(handler);
            var proxy = new ProxyConfig { Host = "original-host", Port = 7890 };
            var settings = new SettingsWindow(proxy, "original-token", false, false);
            settings.TxtHost.Text = "edited-host";
            settings.TxtPort.Text = "1234";
            settings.TxtToken.Text = "edited-token";
            settings.ChkTokenEnabled.IsChecked = true;
            settings.Close();
            Check(!handler.Disposed && handler.Requests == 0, "cancelled settings changed active session");
            Check(proxy.Host == "original-host" && proxy.Port == 7890 && settings.DialogResult != true,
                "closing without Save committed settings");
        });
        Test("Selected repository and expansion master work before template generation", () =>
        {
            var window = new MainWindow();
            try
            {
                var vm = new RepoViewModel(new() { Owner = "a", Repo = "b" }, () => false);
                vm.SetReleases([new() { TagName = "1.0" }, new() { TagName = "0.9" }]);
                window.Repos.Add(vm); window.RepoList.SelectedItem = vm;
                window.BtnToggleAllVersions.IsChecked = false;
                Check(vm.VisibleReleases.All(r => !r.IsExpanded), "collapse all");
                window.BtnToggleAllVersions.IsChecked = true;
                Check(vm.VisibleReleases.All(r => r.IsExpanded), "expand all");
                vm.SetCurrent("1.0");
                Check(window.DetailsContent.IsVisible == false || window.DetailsContent.DataContext == vm, "details selection");
            }
            finally { window.Close(); }
        });
        await TestAsync("Preview header copies selected text without labels and tracks version changes", async () =>
        {
            static void CheckCopy(TextBox field, string expected)
            {
                string? copied = null;
                DataObject.AddCopyingHandler(field, (_, e) =>
                {
                    e.CancelCommand(); // 只检查复制内容，不改动系统剪贴板。
                    copied = e.DataObject.GetData(DataFormats.UnicodeText) as string;
                });
                ApplicationCommands.Copy.Execute(null, field);
                Check(field.IsReadOnly && copied == expected, $"{field.Name}: selected '{field.SelectedText}', expected '{expected}', got '{copied}'");
            }

            var window = new MainWindow();
            try
            {
                var vm = new RepoViewModel(new() { Owner = "concord-net", Repo = "FlClash", CurrentVersion = "v0.9.6" }, () => false);
                vm.SetReleases([new() { TagName = "v0.9.7" }]);
                window.Repos.Add(vm);
                window.RepoList.SelectedItem = vm;
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                Check(window.TxtRepoTitle.Text == vm.DisplayName, $"title binding: '{window.TxtRepoTitle.Text}'");
                window.TxtRepoTitle.Select("concord-net/".Length, "FlClash".Length);
                CheckCopy(window.TxtRepoTitle, "FlClash");
                window.TxtCurrentVersion.SelectAll();
                CheckCopy(window.TxtCurrentVersion, "v0.9.6");
                window.TxtLatestVersion.SelectAll();
                CheckCopy(window.TxtLatestVersion, "v0.9.7");
                vm.SetCurrent("v0.9.7");
                Check(window.TxtCurrentVersion.Text == "v0.9.7", "current version did not refresh");
            }
            finally { window.Close(); }
        });
        await TestAsync("Refresh races cannot overwrite a newly edited repository", async () =>
        {
            var window = new MainWindow();
            try
            {
                var vm = new RepoViewModel(new() { Owner = "a", Repo = "old" }, () => false);
                window.Repos.Add(vm); window.RepoList.SelectedItem = vm;
                var oldResponse = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                FakeHandler.Apply(new(request => request.RequestUri!.AbsolutePath.Contains("/old/")
                    ? oldResponse.Task : Task.FromResult(FakeHandler.Json("[{\"tag_name\":\"new-version\"}]"))));
                var previous = Refresh(window, vm);
                vm.Config.Repo = "new";
                var current = Refresh(window, vm);
                await current;
                oldResponse.SetResult(FakeHandler.Json("[{\"tag_name\":\"stale-version\"}]"));
                await previous;
                Check(vm.LatestVisible?.TagName == "new-version" && !vm.IsLoading, "stale response overwrote edit");
            }
            finally { window.Close(); }
        });
        await TestAsync("Removing a repository while refreshing prevents late mutation", async () =>
        {
            var window = new MainWindow();
            try
            {
                var vm = new RepoViewModel(new() { Owner = "a", Repo = "b" }, () => false);
                window.Repos.Add(vm);
                var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                FakeHandler.Apply(new(_ => pending.Task));
                var refresh = Refresh(window, vm);
                window.Repos.Remove(vm);
                pending.SetResult(FakeHandler.Json("[{\"tag_name\":\"late\"}]"));
                await refresh;
                Check(vm.LatestVisible == null, "late mutation of removed repository");
            }
            finally { window.Close(); }
        });
    }
}
