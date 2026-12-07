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
        public async Task DownloadViewModel_DoesNotEagerlyCreateDetailOrSettingsPages_AndReleasesCleanly()
        {
            Exception? staException = null;
            var done = new ManualResetEventSlim(false);

            var thread = new Thread(() =>
            {
                try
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
                            "Styles/Controls/TabControlStyles.xaml"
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
                        dict["FloattoString"] = new HyperDownloadManager.Converters.FloattoString();
                        dict["TimeSpantoString"] = new HyperDownloadManager.Converters.TimeSpantoString();
                        dict["DownloadStatetoBrush"] = new HyperDownloadManager.Converters.DownloadStatetoBrush();
                        dict["BooltoVisiblity"] = new HyperDownloadManager.Converters.BooltoVisiblity();
                        dict["BooltoReverseVisiblity"] = new HyperDownloadManager.Converters.BooltoReverseVisiblity();
                        dict["ReverseVisiblity"] = new HyperDownloadManager.Converters.ReverseVisiblity();
                        dict["BoolToStatusBrush"] = new HyperDownloadManager.Converters.BoolToStatusBrush();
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

                    // Should not release while separate window is flagged open
                    vm.IsSeparateWindowOpen = true;
                    vm.ReleaseDetailPage();
                    Assert.NotNull(vm.DetailPage);

                    // Once separate window closes, ReleaseDetailPage cleans up and clears reference
                    vm.IsSeparateWindowOpen = false;
                    vm.ReleaseDetailPage();
                    Assert.Null(vm.DetailPage);
                }
                catch (Exception ex)
                {
                    staException = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            Assert.True(done.Wait(TimeSpan.FromSeconds(10)));
            await Task.CompletedTask;

            if (staException != null)
                throw staException;
        }

        [Fact]
        public void Scaling_AddManyDownloadsAcrossContainers_FastO1LookupsAndCachedIcons()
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
                Assert.Equal(count / 2, main.Nodes.Count);
                Assert.Equal(count / 2, multiA.Nodes.Count);
                Assert.Equal(count / 2, main.Paused);
                Assert.Equal(count / 2, multiA.Paused);
                Assert.Equal(0, main.Actives);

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

                // State change updates container counts without timers
                DownloadManager.SetState(created[0], DownloadState.Downloading);
                Assert.Equal(1, main.Actives);
                Assert.Equal((count / 2) - 1, main.Paused);
                DownloadManager.SetState(created[0], DownloadState.Paused);
                Assert.Equal(0, main.Actives);
                Assert.Equal(count / 2, main.Paused);

                // Batch remove container and its downloads cleanly
                ContainerManager.RemoveContainer(multiA, RemoveDownloads: true);
                Assert.Equal(count / 2, DownloadManager.DownloadViewModels.Count);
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
        }
    }
}
