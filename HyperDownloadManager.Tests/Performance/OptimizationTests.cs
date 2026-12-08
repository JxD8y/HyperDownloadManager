using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Repository;
using HyperDownloadManager.Tests.TestInfrastructure;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;
using HyperDownloadManager.ViewModels.Download;
using HyperDownloadManager.ViewModels.Download.Container;

namespace HyperDownloadManager.Tests.Performance
{
    [Collection("FileIntegrity")]
    public sealed class OptimizationTests
    {
        private readonly DownloadTestEnvironment env;

        private static readonly Lazy<System.Windows.Threading.Dispatcher> SharedStaDispatcher = new(() =>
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

        private static void RunOnSta(Action action)
        {
            SharedStaDispatcher.Value.Invoke(action);
        }

        private static Task RunOnStaAsync(Func<Task> action)
        {
            var op = SharedStaDispatcher.Value.InvokeAsync(action);
            return op.Task.Unwrap();
        }

        public OptimizationTests(DownloadTestEnvironment env)
        {
            this.env = env;
        }

        [Fact]
        public async Task LogManager_ConcurrentBurstAndRotation_DoesNotThrottleOrCorruptXml()
        {
            string logDir = env.CreateCaseDirectory("LogBurst");
            LogManager.Load_Logs(logDir);

            try
            {
                const int workerCount = 16;
                const int logsPerWorker = 700; // 11,200 entries * ~170 bytes > 1.46 MB -> guarantees rotation
                string payload = new string('x', 80);

                var sw = Stopwatch.StartNew();
                var tasks = new Task[workerCount];
                for (int w = 0; w < workerCount; w++)
                {
                    int workerId = w;
                    tasks[w] = Task.Run(() =>
                    {
                        for (int i = 0; i < logsPerWorker; i++)
                        {
                            LogManager.Log(
                                MessageLevel.Info,
                                LogSection.Download,
                                $"w{workerId}-i{i}-{payload}",
                                silent: true);
                        }
                    });
                }

                await Task.WhenAll(tasks);
                long enqueueElapsedMs = sw.ElapsedMilliseconds;

                // Non-blocking enqueue should finish very quickly even under 16-way contention.
                Assert.True(enqueueElapsedMs < 5000, $"Enqueue took too long: {enqueueElapsedMs} ms");

                await LogManager.FlushAsync(TimeSpan.FromSeconds(15));

                string[] logFiles = Directory.GetFiles(logDir, "Log-*");
                Assert.True(logFiles.Length >= 2, $"Expected log rotation (>= 2 files), got {logFiles.Length}");
                Assert.Contains(LogManager.CurrentLogFullname, logFiles);

                var serializer = new XmlSerializer(typeof(List<LogViewModel>), new XmlRootAttribute("LogEntries"));
                int totalDeserialized = 0;
                foreach (string file in logFiles)
                {
                    var fi = new FileInfo(file);
                    Assert.True(fi.Length <= 1468006L, $"Log file {fi.Name} exceeded MAXSIZE: {fi.Length}");

                    using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var parsed = serializer.Deserialize(fs) as List<LogViewModel>;
                    Assert.NotNull(parsed);
                    totalDeserialized += parsed!.Count;
                }

                Assert.Equal(workerCount * logsPerWorker, totalDeserialized);
                Assert.True(LogManager.GetLogsSnapshot().Count <= 5000);
            }
            finally
            {
                // Re-point LogManager back to environment root before deleting temp logDir
                LogManager.Load_Logs(Path.Combine(env.RootDir, "Logs"));
            }
        }

        [Fact]
        public Task DownloadViewModel_DoesNotEagerlyCreateDetailOrSettingsPages_AndReleasesCleanly()
        {
            return Task.Run(() => RunOnSta(() =>
            {
                if (System.Windows.Application.Current == null)
                {
                    if (System.Windows.Application.ResourceAssembly == null)
                        System.Windows.Application.ResourceAssembly = typeof(HyperDownloadManager.App).Assembly;

                    var app = new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    var dict = new System.Windows.ResourceDictionary();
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
                        dict.MergedDictionaries.Add(new System.Windows.ResourceDictionary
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

                var container = new ContainerViewModel("TestContainer", -1, 999, null);
                var config = new ConfigViewModel { Connections = 8 };
                var vm = new DownloadViewModel(12345, config, container);

                Assert.Null(vm.DetailPage);
                Assert.Null(vm.DownloadSettingsPage);

                var detail = vm.GetOrCreateDetailPage();
                Assert.NotNull(detail);
                Assert.Same(detail, vm.DetailPage);

                // Simulate Loaded on a hosted Window so IsLoaded/IsVisible/isPageLoaded are active,
                // then invoke ChartUpdate() from a background ThreadPool thread (same as SpeedTimer_Elapsed).
                var hostWin = new System.Windows.Window
                {
                    Width = 800,
                    Height = 600,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None,
                    Opacity = 0,
                    Content = new System.Windows.Controls.Frame { Content = detail }
                };
                hostWin.Show();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.Loaded);

                vm.CurrentSpeed = new UnitValue(512 * 1024);
                vm.RecordSpeedSample(512 * 1024);
                Task.Run(() => detail.ChartUpdate()).GetAwaiter().GetResult();
                System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                    () => { },
                    System.Windows.Threading.DispatcherPriority.Background);

                hostWin.Content = null;
                hostWin.Close();

                // Verify Downloads page XAML bindings initialize cleanly with containers
                var prevContainersForUi = ContainerManager.Containers.ToList();
                var prevMainForUi = ContainerManager.MainContainer;
                var prevCurrentForUi = ContainerManager.CurrentContainer;
                try
                {
                    var mainForUi = new ContainerViewModel("All", 50, 1, null) { IsMain = true };
                    ContainerManager.Containers.Clear();
                    ContainerManager.Containers.Add(mainForUi);
                    ContainerManager.MainContainer = mainForUi;
                    ContainerManager.ChooseContainer(mainForUi.Id);

                    VerifyDownloadsPageBindings();
                }
                finally
                {
                    ContainerManager.Containers.Clear();
                    foreach (var c in prevContainersForUi)
                        ContainerManager.Containers.Add(c);
                    ContainerManager.MainContainer = prevMainForUi;
                    ContainerManager.CurrentContainer = prevCurrentForUi;
                }

                // Should not release while separate window is flagged open
                vm.IsSeparateWindowOpen = true;
                vm.ReleaseDetailPage();
                Assert.NotNull(vm.DetailPage);

                // Once separate window closes, ReleaseDetailPage cleans up and clears reference
                vm.IsSeparateWindowOpen = false;
                vm.ReleaseDetailPage();
                Assert.Null(vm.DetailPage);
            }));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void VerifyDownloadsPageBindings()
        {
            var downloadsPage = new HyperDownloadManager.Views.Downloads();
            var dlWin = new System.Windows.Window
            {
                Width = 900,
                Height = 600,
                ShowInTaskbar = false,
                WindowStyle = System.Windows.WindowStyle.None,
                Opacity = 0,
                Content = new System.Windows.Controls.Frame { Content = downloadsPage }
            };
            dlWin.Show();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { },
                System.Windows.Threading.DispatcherPriority.Loaded);
            dlWin.Content = null;
            dlWin.Close();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(
                () => { },
                System.Windows.Threading.DispatcherPriority.Loaded);
            downloadsPage.DataContext = null;
        }

        [Fact]
        public void Scaling_AddManyDownloadsAcrossContainers_FastO1LookupsAndCachedIcons() => RunOnSta(() =>
        {
            string caseDir = env.CreateCaseDirectory("ManyDownloads");
            string subContainerDir = Path.Combine(caseDir, "SubContainer");
            Directory.CreateDirectory(subContainerDir);

            // Reset managers for isolated test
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

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;
                ContainerManager.ChooseContainer(main.Id);

                ContainerViewModel multiA = ContainerManager.CreateContainer("BatchA", 1000, subContainerDir);

                const int count = 500;
                var created = new List<DownloadViewModel>(count);

                var sw = Stopwatch.StartNew();
                using (LitedbSync.BeginBatch())
                {
                    for (int i = 0; i < count; i++)
                    {
                        var targetContainer = (i % 2 == 0) ? main : multiA;
                        var info = new DownloadUriInfo(
                            resumable: true,
                            size: new UnitValue(1024 * 1024),
                            url: new Uri($"https://example.com/file_{i}.zip"),
                            icon: IOUtility.GetFileIcon($"file_{i}.zip"))
                        {
                            FileName = $"file_{i}.zip",
                            SaveDirectory = targetContainer.Path
                        };

                        var vm = DownloadManager.Create(info, new ConfigViewModel { Connections = 8 }, targetContainer);
                        created.Add(vm);
                    }
                }
                sw.Stop();

                Assert.Equal(count, DownloadManager.DownloadViewModels.Count);
                // "All" container combines downloads from all containers
                Assert.Equal(count, main.Nodes.Count);
                Assert.Equal(count / 2, multiA.Nodes.Count);
                Assert.Equal(count, main.Paused);
                Assert.Equal(count / 2, multiA.Paused);
                Assert.Equal(0, main.Actives);
                Assert.False(main.IsNonMain);
                Assert.True(multiA.IsNonMain);

                // Every download should keep DetailPage & DownloadSettingsPage null until explicitly opened
                Assert.All(created, d =>
                {
                    Assert.Null(d.DetailPage);
                    Assert.Null(d.DownloadSettingsPage);
                });

                // All .zip icons should share the exact same frozen cached BitmapSource instance
                var firstIcon = created[0].Icon;
                if (firstIcon != null)
                {
                    Assert.True(firstIcon.IsFrozen);
                    Assert.All(created, d => Assert.Same(firstIcon, d.Icon));
                }

                // O(1) lookup verification
                foreach (var d in created)
                {
                    Assert.Same(d, DownloadManager.GetDownloadViewModel(d.Id));
                    Assert.True(DownloadManager.Exist(d.Id));
                }

                // State change updates both owning container and All container counts without timers
                DownloadManager.SetState(created[0], DownloadState.Downloading);
                Assert.Equal(1, main.Actives);
                Assert.Equal(count - 1, main.Paused);
                DownloadManager.SetState(created[0], DownloadState.Paused);
                Assert.Equal(0, main.Actives);
                Assert.Equal(count, main.Paused);

                DownloadManager.SetState(created[1], DownloadState.Downloading);
                Assert.Equal(1, multiA.Actives);
                Assert.Equal(1, main.Actives);
                DownloadManager.SetState(created[1], DownloadState.Paused);

                // Batch remove container and its downloads cleanly (removes from both multiA and All)
                ContainerManager.RemoveContainer(multiA, RemoveDownloads: true);
                Assert.Equal(count / 2, DownloadManager.DownloadViewModels.Count);
                Assert.Equal(count / 2, main.Nodes.Count);
                Assert.False(ContainerManager.ContainerExist(multiA.Id));

                Assert.True(sw.ElapsedMilliseconds < 10000, $"Creating {count} downloads took {sw.ElapsedMilliseconds} ms");
            }
            finally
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
                ContainerManager.MainContainer = prevMain;
                ContainerManager.CurrentContainer = prevCurrent;
            }
        });

        [Fact]
        public Task Container_GlobalProgress_SpeedLimit_AndStartConditions_WorkProperly() => RunOnStaAsync(async () =>
        {
            string caseDir = env.CreateCaseDirectory("ContainerFeatures");
            var prevDownloads = DownloadManager.DownloadViewModels.ToList();
            var prevContainers = ContainerManager.Containers.ToList();
            var prevMain = ContainerManager.MainContainer;
            var prevCurrent = ContainerManager.CurrentContainer;

            DownloadManager.DownloadViewModels.Clear();
            ContainerManager.Containers.Clear();

            try
            {
                ContainerViewModel main = ContainerManager.CreateContainer("All", ContainerManager.ContainerMaxCapacity, caseDir);
                main.IsMain = true;
                ContainerManager.MainContainer = main;

                ContainerViewModel limited = ContainerManager.CreateContainer("Limited", 50, caseDir);
                limited.SpeedLimit = 512;
                Assert.True(limited.HasSpeedLimit);
                Assert.Equal("512 KB/s", limited.SpeedLimitText);
                Assert.False(main.HasSpeedLimit);

                limited.SpeedLimit = 2048;
                Assert.Equal("2 MB/s", limited.SpeedLimitText);

                var d1 = DownloadTestEnvironment.CreateModel("https://example.com/a.bin", Path.Combine(caseDir, "a.bin"), 1000, true, 1);
                var d2 = DownloadTestEnvironment.CreateModel("https://example.com/b.bin", Path.Combine(caseDir, "b.bin"), 1000, true, 1);
                d1.Serialized_id = new LiteDB.BsonValue(Guid.NewGuid());
                d2.Serialized_id = new LiteDB.BsonValue(Guid.NewGuid());
                d1.CurrentState = DownloadState.Paused;
                d1.DownloadedSize = new UnitValue(500);
                d2.IsCompleted = true;
                d2.CurrentState = DownloadState.Completed;
                d2.DownloadedSize = new UnitValue(1000);

                limited.AddDownload(d1);
                limited.AddDownload(d2);

                // Byte-weighted progress: (500 + 1000) / 2000 = 75%
                limited.RefreshProgress();
                Assert.Equal(75.0, limited.OverallProgress, 1);
                Assert.Equal("75.0%", limited.OverallProgressText);
                Assert.Equal(75.0, main.OverallProgress, 1);

                // Container schedule: arm relative schedule, verify waiting & status, then cancel
                limited.StartConditionInfo.StartMode = ContainerStartMode.RelativeTime;
                limited.StartConditionInfo.StartAt = TimeSpan.FromSeconds(30);
                limited.ArmSchedule();

                await Task.Delay(100);
                Assert.True(limited.IsScheduled);
                Assert.True(limited.IsWaitingOnSchedule);
                Assert.StartsWith("Starts in", limited.ScheduleStatusText);

                limited.CancelSchedule();
                Assert.False(limited.IsScheduled);
                Assert.False(limited.IsWaitingOnSchedule);
                Assert.Equal(string.Empty, limited.ScheduleStatusText);
            }
            finally
            {
                DownloadManager.ClearDownloads();
                ContainerManager.ClearContainers();
                DownloadManager.DownloadViewModels.Clear();
                ContainerManager.Containers.Clear();
                foreach (var c in prevContainers)
                    ContainerManager.Containers.Add(c);
                foreach (var d in prevDownloads)
                    DownloadManager.DownloadViewModels.Add(d);
                ContainerManager.MainContainer = prevMain;
                ContainerManager.CurrentContainer = prevCurrent;
            }
        });
    }
}
