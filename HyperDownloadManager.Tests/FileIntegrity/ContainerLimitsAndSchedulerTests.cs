using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using HyperDownloadManager.Dialogs.DownloadDialog;
using HyperDownloadManager.Repository;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;
using HyperDownloadManager.Views.Pages.Download;
using LiteDB;

namespace HyperDownloadManager.Tests.FileIntegrity
{
    [Collection("FileIntegrity")]
    [Trait("Category", "FileIntegrity")]
    [Trait("Subcategory", "ContainerLimitsAndScheduler")]
    public sealed class ContainerLimitsAndSchedulerTests
    {
        private readonly DownloadTestEnvironment env;

        private static readonly Lazy<System.Windows.Threading.Dispatcher> StaDispatcher = new(() =>
        {
            var ready = new ManualResetEventSlim(false);
            System.Windows.Threading.Dispatcher? dispatcher = null;
            var staThread = new Thread(() =>
            {
                dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                ready.Set();
                System.Windows.Threading.Dispatcher.Run();
            });
            staThread.IsBackground = true;
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            ready.Wait();
            return dispatcher!;
        });

        public ContainerLimitsAndSchedulerTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        private static Task RunOnStaAsync(Func<Task> action)
        {
            return StaDispatcher.Value.InvokeAsync(action).Task.Unwrap();
        }

        private static void RunOnSta(Action action)
        {
            StaDispatcher.Value.Invoke(action);
        }

        private static void EnsureWpfResourcesLoaded()
        {
            if (Application.Current != null)
                return;

            if (Application.ResourceAssembly == null)
                Application.ResourceAssembly = typeof(HyperDownloadManager.App).Assembly;

            var app = new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };
            var dict = new ResourceDictionary();
            foreach (string relPath in new[]
            {
                "Styles/Colors.xaml",
                "Themes/DarkTheme.xaml",
                "Styles/Controls/ComboBoxStyles.xaml",
                "Styles/Controls/ContextMenuStyles.xaml",
                "Styles/Controls/PrimaryControls.xaml",
                "Styles/Controls/ScrollBarsStyles.xaml",
                "Styles/Controls/SliderStyles.xaml",
                "Styles/Controls/SwitcheStyles.xaml",
                "Styles/Controls/TabControlStyles.xaml",
                "Styles/Controls/XceedStyles.xaml"
            })
            {
                dict.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"/HyperDownloadManager;component/{relPath}", UriKind.Relative)
                });
            }
            dict["DefaultFont"] = new System.Windows.Media.FontFamily("Segoe UI");
            dict["DisplayFont"] = new System.Windows.Media.FontFamily("Segoe UI");
            dict["MonoFont"] = new System.Windows.Media.FontFamily("Consolas");
            dict["BooltoBrush"] = new HyperDownloadManager.Converters.BooltoBrush();
            dict["BoolToStatusBrush"] = new HyperDownloadManager.Converters.BoolToStatusBrush();
            dict["LongtoString"] = new HyperDownloadManager.Converters.LongTostring();
            dict["SizeUnittoString"] = new HyperDownloadManager.Converters.SizeUnittoString();
            dict["BooltoReverseVisiblity"] = new HyperDownloadManager.Converters.BooltoReverseVisiblity();
            dict["FloattoString"] = new HyperDownloadManager.Converters.FloattoString();
            dict["BooltoVisiblity"] = new HyperDownloadManager.Converters.BooltoVisiblity();
            dict["TimeSpantoString"] = new HyperDownloadManager.Converters.TimeSpantoString();
            dict["DownloadStatetoBrush"] = new HyperDownloadManager.Converters.DownloadStatetoBrush();
            dict["ReverseVisiblity"] = new HyperDownloadManager.Converters.ReverseVisiblity();
            dict["DoubletoString"] = new HyperDownloadManager.Converters.DoubletoString();
            dict["ReverseBool"] = new HyperDownloadManager.Converters.ReverseBool();
            dict["BoolToOpacity"] = new HyperDownloadManager.Converters.BoolToOpacity();
            dict["StringToVisibilityConverter"] = new HyperDownloadManager.Converters.StringToVisibilityConverter();
            dict["PingToBrush"] = new HyperDownloadManager.Converters.PingToBrush();
            app.Resources = dict;
        }

        private static (List<DownloadViewModel> PrevDownloads, List<ContainerViewModel> PrevContainers, ContainerViewModel? PrevMain, ContainerViewModel? PrevCurrent) SnapshotAndResetManagers()
        {
            var prevDownloads = DownloadManager.DownloadViewModels.ToList();
            var prevContainers = ContainerManager.Containers.ToList();
            var prevMain = ContainerManager.MainContainer;
            var prevCurrent = ContainerManager.CurrentContainer;

            DownloadManager.DownloadViewModels.Clear();
            DownloadManager.Running.Clear();
            DownloadManager.Paused.Clear();
            DownloadManager.Completed.Clear();
            DownloadManager.ScheduledDownloads.Clear();
            ContainerManager.Containers.Clear();

            return (prevDownloads, prevContainers, prevMain, prevCurrent);
        }

        private static void RestoreManagers(
            List<DownloadViewModel> prevDownloads,
            List<ContainerViewModel> prevContainers,
            ContainerViewModel? prevMain,
            ContainerViewModel? prevCurrent)
        {
            DownloadManager.ClearDownloads();
            ContainerManager.ClearContainers();
            DownloadManager.DownloadViewModels.Clear();
            DownloadManager.Running.Clear();
            DownloadManager.Paused.Clear();
            DownloadManager.Completed.Clear();
            DownloadManager.ScheduledDownloads.Clear();
            ContainerManager.Containers.Clear();

            foreach (var c in prevContainers)
                ContainerManager.Containers.Add(c);
            foreach (var d in prevDownloads)
                DownloadManager.DownloadViewModels.Add(d);

            ContainerManager.MainContainer = prevMain!;
            ContainerManager.CurrentContainer = prevCurrent;
        }

        [Fact]
        public async Task SpeedLimit_LiveIncreaseOrRemoval_WakesWaitingWorkersImmediatelyAndMatchesSha256()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 97);
            string dir = env.CreateCaseDirectory(nameof(SpeedLimit_LiveIncreaseOrRemoval_WakesWaitingWorkersImmediatelyAndMatchesSha256));
            string savePath = Path.Combine(dir, "live_speed_unthrottle.bin");

            // Start heavily throttled at 16 KB/s across 4 connections (would take ~32s if not updated).
            DownloadViewModel model = DownloadTestEnvironment.CreateModel(
                server.FileUrl, savePath, server.Payload.Length, resumable: true, connections: 4, speedLimitKb: 16);

            var sw = Stopwatch.StartNew();
            await model.Supervisor!.StartAsync(ignoreCondition: true);
            await Task.Delay(350);

            // Live change to unlimited (0) must wake waiting rate-limiter delays immediately.
            model.ConfigViewModel!.SpeedLimit = 0;

            DownloadState state = await DownloadTestEnvironment.WaitUntilTerminalAsync(model, TimeSpan.FromSeconds(15));
            sw.Stop();

            Assert.Equal(DownloadState.Completed, state);
            Assert.Equal(4u, model.ConfigViewModel.Connections);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"Expected fast completion after removing speed limit, took {sw.Elapsed.TotalSeconds:F2}s");
            Assert.Equal(server.ExpectedSha256, FaultInjectingHttpServer.ComputeFileSha256(savePath));
        }

        [Fact]
        public void ContainerSpeedLimit_AppliesToAllDownloadsInSettings_AndOnAdd()
        {
            string caseDir = env.CreateCaseDirectory(nameof(ContainerSpeedLimit_AppliesToAllDownloadsInSettings_AndOnAdd));
            var snap = SnapshotAndResetManagers();

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;

                ContainerViewModel container = ContainerManager.CreateContainer("SpeedSync", 20, caseDir);
                container.SpeedLimit = 512;

                var d1 = DownloadTestEnvironment.CreateModel("https://example.com/1.bin", Path.Combine(caseDir, "1.bin"), 1024 * 1024, true, 4, speedLimitKb: 0);
                var d2 = DownloadTestEnvironment.CreateModel("https://example.com/2.bin", Path.Combine(caseDir, "2.bin"), 1024 * 1024, true, 4, speedLimitKb: 2048);
                d1.Serialized_id = new BsonValue(Guid.NewGuid());
                d2.Serialized_id = new BsonValue(Guid.NewGuid());

                Assert.True(container.AddDownload(d1));
                Assert.True(container.AddDownload(d2));

                // Container speed limit applies immediately to every download's settings.
                Assert.Equal(512L, d1.ConfigViewModel!.SpeedLimit);
                Assert.Equal(512L, d2.ConfigViewModel!.SpeedLimit);

                // Updating container speed limit updates every download inside it.
                container.SpeedLimit = 1024;
                Assert.Equal(1024L, d1.ConfigViewModel.SpeedLimit);
                Assert.Equal(1024L, d2.ConfigViewModel.SpeedLimit);

                // Resetting container speed limit to 0 (unlimited) updates every download inside it.
                container.SpeedLimit = 0;
                Assert.Equal(0L, d1.ConfigViewModel.SpeedLimit);
                Assert.Equal(0L, d2.ConfigViewModel.SpeedLimit);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        }

        [Fact]
        public void ContainerLimits_MaxDownloadCountAndMaxTotalSize_EnforcedWithoutOrphaningOnMove()
        {
            string caseDir = env.CreateCaseDirectory(nameof(ContainerLimits_MaxDownloadCountAndMaxTotalSize_EnforcedWithoutOrphaningOnMove));
            var snap = SnapshotAndResetManagers();

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;

                ContainerViewModel source = ContainerManager.CreateContainer("Source", 10, caseDir);
                ContainerViewModel target = ContainerManager.CreateContainer("Limited", 2, caseDir);
                target.MaxOccupied = 1; // 1 GB max total size

                long size600Mb = 600L * 1024L * 1024L;
                long size200Mb = 200L * 1024L * 1024L;

                var d1 = DownloadTestEnvironment.CreateModel("https://example.com/a.bin", Path.Combine(caseDir, "a.bin"), size600Mb, true, 4);
                var d2 = DownloadTestEnvironment.CreateModel("https://example.com/b.bin", Path.Combine(caseDir, "b.bin"), size600Mb, true, 4);
                var d3 = DownloadTestEnvironment.CreateModel("https://example.com/c.bin", Path.Combine(caseDir, "c.bin"), size200Mb, true, 4);
                var d4 = DownloadTestEnvironment.CreateModel("https://example.com/d.bin", Path.Combine(caseDir, "d.bin"), size200Mb, true, 4);
                d1.Serialized_id = new BsonValue(Guid.NewGuid());
                d2.Serialized_id = new BsonValue(Guid.NewGuid());
                d3.Serialized_id = new BsonValue(Guid.NewGuid());
                d4.Serialized_id = new BsonValue(Guid.NewGuid());

                Assert.True(target.AddDownload(d1));
                Assert.True(source.AddDownload(d2));

                // d2 (600 MB) + d1 (600 MB) = 1.2 GB > 1 GB -> rejected!
                Assert.False(target.CanAcceptDownload(d2.FileSize.OriginData, out string? sizeReason));
                Assert.Contains("maximum total size", sizeReason, StringComparison.OrdinalIgnoreCase);

                // Moving d2 into target must fail WITHOUT removing d2 from source.
                ContainerManager.MoveDownload(d2, target);
                Assert.Contains(d2, source.Nodes);
                Assert.Equal(source.Id, d2.ContainerId);
                Assert.DoesNotContain(d2, target.Nodes);

                // d3 (200 MB) fits under 1 GB (600 + 200 = 800 MB) and under count 2 (1 -> 2).
                Assert.True(target.AddDownload(d3));
                Assert.Equal(2, target.Nodes.Count);

                // d4 (200 MB) fits under 1 GB (800 + 200 <= 1024 MB), but count 2 is full!
                Assert.False(target.CanAcceptDownload(d4.FileSize.OriginData, out string? countReason));
                Assert.Contains("maximum download count", countReason, StringComparison.OrdinalIgnoreCase);
                Assert.False(target.AddDownload(d4));
                Assert.Equal(2, target.Nodes.Count);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        }

        [Fact]
        public async Task PerContainerScheduler_OrdersStarts_RespectsConcurrency_PreservesConnections_AndHandlesTimerSchedule()
        {
            await using var smallServer = new FaultInjectingHttpServer(128 * 1024 + 17);
            await using var largeServer = new FaultInjectingHttpServer(384 * 1024 + 53);

            int maxObservedDownloadsConcurrent = 0;
            var startedOrder = new List<string>();
            var orderLock = new object();

            string caseDir = env.CreateCaseDirectory(nameof(PerContainerScheduler_OrdersStarts_RespectsConcurrency_PreservesConnections_AndHandlesTimerSchedule));
            var snap = SnapshotAndResetManagers();

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;

                ContainerViewModel batch = ContainerManager.CreateContainer("BatchSched", 20, caseDir);
                batch.MaxConcurrentDownloads = 2;
                batch.ScheduleOrder = ContainerScheduleOrder.SmallestFirst;

                // Create 6 downloads: 3 large (first in list) and 3 small (last in list), each with 4 connections.
                var downloads = new List<DownloadViewModel>();
                for (int i = 0; i < 6; i++)
                {
                    bool isSmall = i >= 3;
                    string url = isSmall ? smallServer.FileUrl : largeServer.FileUrl;
                    long size = isSmall ? smallServer.Payload.Length : largeServer.Payload.Length;
                    string tag = isSmall ? $"small_{i}" : $"large_{i}";
                    string savePath = Path.Combine(caseDir, $"{tag}.bin");

                    var d = DownloadTestEnvironment.CreateModel(url, savePath, size, resumable: true, connections: 4);
                    d.Serialized_id = new BsonValue(Guid.NewGuid());
                    batch.AddDownload(d);
                    downloads.Add(d);
                }

                // Observe max concurrent active downloads via PropertyChanged on IsWorking.
                foreach (var d in downloads)
                {
                    d.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(DownloadViewModel.IsWorking))
                        {
                            lock (orderLock)
                            {
                                if (d.IsWorking)
                                {
                                    int busyNow = downloads.Count(x => x.IsWorking);
                                    if (busyNow > maxObservedDownloadsConcurrent)
                                        maxObservedDownloadsConcurrent = busyNow;
                                    startedOrder.Add(d.CurrentFileName ?? "");
                                }
                            }
                        }
                    };
                }

                // Arm container relative timer schedule (250 ms) and trigger StartAllDownload(ignoreCondition: false).
                batch.StartConditionInfo.StartMode = ContainerStartMode.RelativeTime;
                batch.StartConditionInfo.StartAt = TimeSpan.FromMilliseconds(250);
                batch.StartAllDownload(ignoreCondition: false);

                Assert.True(batch.IsWaitingOnSchedule);
                // Wait for all 6 downloads to complete via scheduled container start + scheduler handoff.
                DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                while (DateTime.UtcNow < deadline)
                {
                    if (downloads.All(d => d.CurrentState == DownloadState.Completed && !d.IsWorking))
                        break;
                    await Task.Delay(50);
                }

                Assert.All(downloads, d =>
                {
                    Assert.Equal(DownloadState.Completed, d.CurrentState);
                    // Connections per download MUST remain 4 (never reduced to 1 under high download count).
                    Assert.Equal(4u, d.ConfigViewModel!.Connections);
                });

                // Max concurrent downloads observed should never exceed MaxConcurrentDownloads (2).
                Assert.True(maxObservedDownloadsConcurrent <= 2, $"Observed {maxObservedDownloadsConcurrent} concurrent downloads, expected <= 2.");
                Assert.True(maxObservedDownloadsConcurrent >= 1);

                // SmallestFirst order: first two started downloads must be small_*.bin.
                Assert.True(startedOrder.Count >= 6);
                Assert.StartsWith("small_", startedOrder[0]);
                Assert.StartsWith("small_", startedOrder[1]);

                // Verify exact SHA-256 of every downloaded file.
                for (int i = 0; i < downloads.Count; i++)
                {
                    string expectedSha = i >= 3 ? smallServer.ExpectedSha256 : largeServer.ExpectedSha256;
                    Assert.Equal(expectedSha, FaultInjectingHttpServer.ComputeFileSha256(downloads[i].FileSavePath!));
                }

                Assert.False(batch.IsSchedulerRunning);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        }

        [Fact]
        public async Task PerContainerScheduler_PauseAll_StopsSchedulerAndPreventsQueuedItemsFromStarting()
        {
            await using var server = new FaultInjectingHttpServer(512 * 1024 + 11);
            server.FaultPolicy = (_, _) => (null, null, 200);

            string caseDir = env.CreateCaseDirectory(nameof(PerContainerScheduler_PauseAll_StopsSchedulerAndPreventsQueuedItemsFromStarting));
            var snap = SnapshotAndResetManagers();

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;

                ContainerViewModel batch = ContainerManager.CreateContainer("StopAllTest", 10, caseDir);
                batch.MaxConcurrentDownloads = 1;

                var d1 = DownloadTestEnvironment.CreateModel(server.FileUrl, Path.Combine(caseDir, "1.bin"), server.Payload.Length, true, 2);
                var d2 = DownloadTestEnvironment.CreateModel(server.FileUrl, Path.Combine(caseDir, "2.bin"), server.Payload.Length, true, 2);
                var d3 = DownloadTestEnvironment.CreateModel(server.FileUrl, Path.Combine(caseDir, "3.bin"), server.Payload.Length, true, 2);
                d1.Serialized_id = new BsonValue(Guid.NewGuid());
                d2.Serialized_id = new BsonValue(Guid.NewGuid());
                d3.Serialized_id = new BsonValue(Guid.NewGuid());

                batch.AddDownload(d1);
                batch.AddDownload(d2);
                batch.AddDownload(d3);

                batch.StartAllDownload(ignoreCondition: true);
                await Task.Delay(300);

                Assert.True(batch.IsSchedulerRunning);

                batch.PauseAllDownload();
                Assert.False(batch.IsSchedulerRunning);

                await Task.Delay(500);
                Assert.False(d2.IsWorking);
                Assert.False(d3.IsWorking);
                Assert.NotEqual(DownloadState.Downloading, d2.CurrentState);
                Assert.NotEqual(DownloadState.Downloading, d3.CurrentState);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        }

        [Fact]
        public async Task NewDownloadDialog_BatchMultilineAndDuplicateUrlHandling_WorksProperly()
        {
            await using var server = new FaultInjectingHttpServer(64 * 1024 + 5);
            string url1 = server.FileUrl + "?part=very_long_download_file_name_for_horizontal_scroll_check_1.bin";
            string url2 = server.FileUrl + "?part=very_long_download_file_name_for_horizontal_scroll_check_2.bin";

            await RunOnStaAsync(async () =>
            {
                EnsureWpfResourcesLoaded();

                string caseDir = env.CreateCaseDirectory(nameof(NewDownloadDialog_BatchMultilineAndDuplicateUrlHandling_WorksProperly));
                var snap = SnapshotAndResetManagers();

                try
                {
                    await VerifyBatchMultilineAndDuplicatesOnStaAsync(caseDir, url1, url2);
                }
                finally
                {
                    RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
                }
            });
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static async Task VerifyBatchMultilineAndDuplicatesOnStaAsync(string caseDir, string url1, string url2)
        {
            ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
            main.IsMain = true;
            ContainerManager.MainContainer = main;
            ContainerManager.ChooseContainer(main.Id);

            // Opening with multiline URLs enters multi-link mode and ignores duplicate url1
            var dialog = new NewDownloadDialog(new[] { url1, url2, url1 }, main);
            Assert.Equal(System.Windows.Visibility.Visible, dialog.MultiModeContainerHost.Visibility);
            Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, dialog.multiDataDownloadGrid.HorizontalScrollBarVisibility);

            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && dialog.MultiDownloadList.Count < 2)
            {
                await Task.Delay(50);
            }

            Assert.Equal(2, dialog.MultiDownloadList.Count);
            Assert.Contains("duplicate", dialog.alertText.Text, StringComparison.OrdinalIgnoreCase);

            // Dropping the exact same URL again ignores it and informs the user
            await dialog.AddUrlsToBatchAsync(new[] { url2 });
            Assert.Equal(2, dialog.MultiDownloadList.Count);
            Assert.Contains("Duplicate URL ignored", dialog.alertText.Text, StringComparison.OrdinalIgnoreCase);

            dialog.multiDataDownloadGrid.ItemsSource = null;
            dialog.ConditionDownload.ItemsSource = null;
            dialog.DataContext = null;
        }

        [Fact]
        public void DownloadsList_LongFileName_ExpandsWithWindowResizeWithoutBreakingLayout() => RunOnSta(() =>
        {
            EnsureWpfResourcesLoaded();

            string caseDir = env.CreateCaseDirectory(nameof(DownloadsList_LongFileName_ExpandsWithWindowResizeWithoutBreakingLayout));
            var snap = SnapshotAndResetManagers();

            try
            {
                VerifyLongFileNameResizeOnSta(caseDir);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                StaDispatcher.Value.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.SystemIdle);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        });

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void VerifyLongFileNameResizeOnSta(string caseDir)
        {
            var originalDownloadsRef = DownloadManager.DownloadViewModels;
            var originalContainersRef = ContainerManager.Containers;
            DownloadManager.DownloadViewModels = new System.Collections.ObjectModel.ObservableCollection<DownloadViewModel>();
            ContainerManager.Containers = new System.Collections.ObjectModel.ObservableCollection<ContainerViewModel>();
            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;
                ContainerManager.ChooseContainer(main.Id);

                string longFileName = "very_long_release_distribution_package_v2026_12_08_windows_x64_full_installer_bundle.tar.gz";
                var dl = DownloadTestEnvironment.CreateModel(
                    "https://example.com/" + longFileName,
                    Path.Combine(caseDir, longFileName),
                    10 * 1024 * 1024,
                    resumable: true,
                    connections: 4);
                dl.Serialized_id = new BsonValue(Guid.NewGuid());
                main.AddDownload(dl);

                var page = new HyperDownloadManager.Views.Downloads();
                var win = new Window
                {
                    Width = 900,
                    Height = 600,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Opacity = 0,
                    Content = new System.Windows.Controls.Frame { Content = page }
                };
                win.Show();
                StaDispatcher.Value.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);

                var nameTextBlock = FindTextBlockByText(page.downloadscontainer, longFileName);
                Assert.NotNull(nameTextBlock);
                Assert.True(double.IsPositiveInfinity(nameTextBlock!.MaxWidth));
                double narrowWidth = nameTextBlock.ActualWidth;

                win.Width = 1600;
                StaDispatcher.Value.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);

                double wideWidth = nameTextBlock.ActualWidth;
                Assert.True(wideWidth > 360, $"Expected filename width > 360 at 1600px window width, got {wideWidth:F1}");
                Assert.True(wideWidth > narrowWidth, $"Expected filename to expand on window resize ({narrowWidth:F1} -> {wideWidth:F1})");

                page.ContainerTabsControl.ItemsSource = null;
                page.downloadscontainer.ItemsSource = null;
                page.DataContext = null;
                win.Content = null;
                win.Close();
            }
            finally
            {
                DownloadManager.DownloadViewModels = originalDownloadsRef;
                ContainerManager.Containers = originalContainersRef;
            }
        }

        private static System.Windows.Controls.TextBlock? FindTextBlockByText(DependencyObject root, string targetText)
        {
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is System.Windows.Controls.TextBlock tb && tb.Text == targetText)
                    return tb;

                var found = FindTextBlockByText(child, targetText);
                if (found != null)
                    return found;
            }
            return null;
        }

        [Fact]
        public void NewDownloadDialog_MultiLinkMode_MovesContainerSelectorAboveSavePath_AndSettingsPagesInitialize() => RunOnSta(() =>
        {
            EnsureWpfResourcesLoaded();

            string caseDir = env.CreateCaseDirectory(nameof(NewDownloadDialog_MultiLinkMode_MovesContainerSelectorAboveSavePath_AndSettingsPagesInitialize));
            var snap = SnapshotAndResetManagers();

            try
            {
                VerifyDialogsAndSettingsPagesOnSta(caseDir);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                StaDispatcher.Value.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.SystemIdle);
            }
            finally
            {
                RestoreManagers(snap.PrevDownloads, snap.PrevContainers, snap.PrevMain, snap.PrevCurrent);
            }
        });

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void VerifyDialogsAndSettingsPagesOnSta(string caseDir)
        {
            var originalDownloadsRef = DownloadManager.DownloadViewModels;
            DownloadManager.DownloadViewModels = new System.Collections.ObjectModel.ObservableCollection<DownloadViewModel>();
            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;
                ContainerManager.ChooseContainer(main.Id);

                ContainerViewModel custom = ContainerManager.CreateContainer("Custom", 20, caseDir);
                custom.SpeedLimit = 1024;
                custom.MaxOccupied = 5;

                // Verify NewDownloadDialog multi-link mode relocates container selector above save folder
                var newDlDialog = new NewDownloadDialog();
                Assert.NotNull(newDlDialog.AdvancedContainerHost.Content);
                Assert.Null(newDlDialog.MultiModeContainerHost.Content);
                Assert.Equal(Visibility.Collapsed, newDlDialog.MultiModeContainerHost.Visibility);

                // Toggle into multi-link mode
                var toggleMethod = typeof(NewDownloadDialog).GetMethod(
                    "multiLinkMode_MouseLeftButtonDown",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(toggleMethod);
                toggleMethod!.Invoke(newDlDialog, new object?[] { newDlDialog, null });

                Assert.Null(newDlDialog.AdvancedContainerHost.Content);
                Assert.Same(newDlDialog.ContainmentSettings, newDlDialog.MultiModeContainerHost.Content);
                Assert.Equal(Visibility.Visible, newDlDialog.MultiModeContainerHost.Visibility);
                Assert.Equal(Visibility.Visible, newDlDialog.containername.Visibility);

                // Set container name and check subfolder preview
                newDlDialog.FilePath.Text = caseDir;
                newDlDialog.containername.Text = "MyBatch";
                Assert.Equal(Visibility.Visible, newDlDialog.ContainerSubfolderHint.Visibility);
                Assert.Contains(Path.Combine(caseDir, "MyBatch"), newDlDialog.ContainerSubfolderHint.Text);

                // Toggle back to single-link mode
                toggleMethod.Invoke(newDlDialog, new object?[] { newDlDialog, null });
                Assert.Same(newDlDialog.ContainmentSettings, newDlDialog.AdvancedContainerHost.Content);
                Assert.Equal(Visibility.Collapsed, newDlDialog.MultiModeContainerHost.Visibility);

                // Verify DownloadSettingsView, ContainerSettingsView, and NewContainerDialog initialize cleanly with sliders
                var dlModel = DownloadTestEnvironment.CreateModel("https://example.com/f.zip", Path.Combine(caseDir, "f.zip"), 10 * 1024 * 1024, true, 4);
                dlModel.Serialized_id = new BsonValue(Guid.NewGuid());
                custom.AddDownload(dlModel);

                var dlSettings = new DownloadSettingsView(dlModel);
                Assert.Equal("1 MB/s", dlSettings.SpeedLimitValueText.Text);
                dlSettings.ConditionDownload.ItemsSource = null;
                dlSettings.DataContext = null;

                var cnSettings = new ContainerSettingsView(custom);
                Assert.Equal("20", cnSettings.MaxDownloadValueText.Text);
                Assert.Equal("5 GB", cnSettings.MaxFileSizeValueText.Text);
                Assert.Equal("1 MB/s", cnSettings.MaxSpeedValueText.Text);
                cnSettings.downloadGrid.ItemsSource = null;
                cnSettings.DataContext = null;

                var newCnDialog = new NewContainerDialog();
                Assert.Equal("Unlimited", newCnDialog.MaxFileSizeValueText.Text);
                Assert.Equal("Unlimited", newCnDialog.MaxSpeedValueText.Text);
                newCnDialog.downloadGrid.ItemsSource = null;
                newCnDialog.DataContext = null;

                newDlDialog.multiDataDownloadGrid.ItemsSource = null;
                newDlDialog.ConditionDownload.ItemsSource = null;
                newDlDialog.DataContext = null;
            }
            finally
            {
                DownloadManager.DownloadViewModels = originalDownloadsRef;
            }
        }
    }
}
