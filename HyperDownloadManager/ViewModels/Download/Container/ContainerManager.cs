using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using HyperDownloadManager.Dialogs.MessageBoxDialog;
using HyperDownloadManager.Log;
using HyperDownloadManager.Repository;
using HyperDownloadManager.Utils;
using LiteDB;

namespace HyperDownloadManager.ViewModels.Download.Container
{
    public static class ContainerManager
    {
        public const int ContainerMaxCapacity = 50;
        public static ContainerViewModel MainContainer = new ContainerViewModel();
        public static ContainerViewModel? CurrentContainer = MainContainer;
        public static ObservableCollection<ContainerViewModel> Containers = new ObservableCollection<ContainerViewModel>() { };
        private static readonly Dictionary<int, ContainerViewModel> ContainersById = new Dictionary<int, ContainerViewModel>();
        private static readonly object ContainersLock = new object();
        public static string DefaultContainerName = "Container-";
        public static event EventHandler<EventArgs>? OnSelectedContainerChanged;
        public static string MainContainerName { get; set; } = "All";

        private static void RegisterContainer(ContainerViewModel container)
        {
            lock (ContainersLock)
            {
                Containers.Add(container);
                ContainersById[container.Id] = container;
            }
        }

        private static void UnregisterContainer(ContainerViewModel container)
        {
            lock (ContainersLock)
            {
                Containers.Remove(container);
                ContainersById.Remove(container.Id);
            }
        }

        public static int CreateContainer(string name, BsonValue? sid, int ContainerMax = ContainerMaxCapacity, string savePath = "")
        {
            if (sid == null)
                sid = new BsonValue(Guid.NewGuid());
            lock (ContainersLock)
            {
                int id = GetLastContainerIndex() + 1;
                ContainerViewModel container = new ContainerViewModel(name, ContainerMax, id, sid);
                container.CreationTime = DateTime.Now;
                container.Serialized_id = new BsonValue(Guid.NewGuid());
                if (savePath != string.Empty)
                {
                    container.Path = savePath;
                }
                else
                {
                    container.Path = GlobalSupervisor.GeneralSettingsViewModel.DefaultDownloadFolder ?? IOUtility.GetSystemDownloadFolder() ?? "";
                    if (container.Path == "")
                        throw new Exception("cannot find system's default download directory");
                }
                RegisterContainer(container);
                SaveNewContainer(container);
                return id;
            }
        }

        private static int GetLastContainerIndex()
        {
            if (Containers != null && Containers.Count > 0)
            {
                var lastContainer = Containers.Last();
                return lastContainer.Id;
            }
            return 0;
        }

        public static ContainerViewModel CreateContainer(string name, int ContainerMax = ContainerMaxCapacity, string savePath = "")
        {
            lock (ContainersLock)
            {
                int id = GetLastContainerIndex() + 1;
                ContainerViewModel container = new ContainerViewModel(name, ContainerMax, id, null);
                container.CreationTime = DateTime.Now;
                container.Serialized_id = new BsonValue(Guid.NewGuid());
                if (savePath != "")
                {
                    container.Path = savePath;
                }
                else
                {
                    container.Path = GlobalSupervisor.GeneralSettingsViewModel.DefaultDownloadFolder ?? IOUtility.GetSystemDownloadFolder() ?? "";
                    if (container.Path == "")
                        throw new Exception("cannot find system's default download directory");
                }
                SaveNewContainer(container);
                RegisterContainer(container);
                return container;
            }
        }

        private static ContainerViewModel LoadContainer(ContainerViewModel viewModel)
        {
            lock (ContainersLock)
            {
                ContainerViewModel container = new ContainerViewModel(viewModel.Name, viewModel.MaxCapacity, viewModel.Id, null);
                container.IsMain = viewModel.IsMain;
                container.Path = viewModel.Path;
                container.Description = viewModel.Description;
                container.MaxCapacity = viewModel.MaxCapacity;
                container.MaxOccupied = viewModel.MaxOccupied;
                container.MaxConcurrentDownloads = viewModel.MaxConcurrentDownloads;
                container.ScheduleOrder = viewModel.ScheduleOrder;
                container.SpeedLimit = viewModel.SpeedLimit;
                container.StartConditionInfo = viewModel.StartConditionInfo ?? new Condition.ContainerStartConditionInfo(ContainerStartMode.Instant);
                container.Serialized_id = viewModel.Serialized_id;
                container.CreationTime = viewModel.CreationTime;
                if (container.IsMain)
                {
                    container.Path = GlobalSupervisor.GeneralSettingsViewModel.DefaultDownloadFolder ?? IOUtility.GetSystemDownloadFolder() ?? "";
                    if (container.Path == "")
                        throw new Exception("cannot find system's default download directory");
                }
                RegisterContainer(container);
                return container;
            }
        }

        #region Oprations
        public static bool ContainerExist(string name)
        {
            lock (ContainersLock)
            {
                foreach (ContainerViewModel container in Containers)
                {
                    if (container.Name == name)
                        return true;
                }
                return false;
            }
        }

        public static bool ContainerExist(int id)
        {
            lock (ContainersLock)
            {
                return ContainersById.ContainsKey(id);
            }
        }

        public static ContainerViewModel GetContainer(int Id)
        {
            lock (ContainersLock)
            {
                if (ContainersById.TryGetValue(Id, out ContainerViewModel? found))
                    return found;

                return Containers.First(cn => cn.Id == Id);
            }
        }

        public static void RemoveContainer(ContainerViewModel container, bool RemoveDownloads = false)
        {
            if (Containers.Contains(container))
            {
                container.CancelSchedule();
                using (LitedbSync.BeginBatch())
                {
                    if (!RemoveDownloads)
                    {
                        foreach (DownloadViewModel node in container.Nodes.ToList())
                        {
                            container.DeleteDownload(node);
                            MainContainer?.AddCombinedViewNode(node);
                        }
                    }
                    else
                    {
                        foreach (DownloadViewModel node in container.Nodes.ToList())
                        {
                            DownloadManager.Remove(node);
                        }
                    }
                    UnregisterContainer(container);
                    RemoveContainer(container.Serialized_id);
                }
            }
        }

        public static void RemoveContainer(int Id, bool RemoveDownloads = false)
        {
            ContainerViewModel container = GetContainer(Id);
            if (Containers.Contains(container))
            {
                container.CancelSchedule();
                using (LitedbSync.BeginBatch())
                {
                    if (!RemoveDownloads)
                    {
                        foreach (DownloadViewModel node in container.Nodes.ToList())
                        {
                            container.DeleteDownload(node);
                            MainContainer?.AddCombinedViewNode(node);
                        }
                    }
                    else
                    {
                        foreach (DownloadViewModel node in container.Nodes.ToList())
                        {
                            DownloadManager.Remove(node);
                        }
                    }
                    UnregisterContainer(container);
                }
            }
        }

        public static void DeselectContainer()
        {
            if (CurrentContainer != null)
            {
                CurrentContainer.IsCurrentContainer = false;
                CurrentContainer = null;
            }
        }

        public static void PauseContainerNodes(ContainerViewModel container)
        {
            container.PauseAllDownload();
        }

        public static void StartContainerNodes(ContainerViewModel container)
        {
            container.StartAllDownload();
        }

        public static void ChooseContainer(int id)
        {
            ContainerViewModel container = GetContainer(id);
            if (CurrentContainer != null)
                CurrentContainer.IsCurrentContainer = false;
            CurrentContainer = container;
            container.IsCurrentContainer = true;
            OnSelectedContainerChanged?.Invoke(container, EventArgs.Empty);
        }

        public static void MoveDownload(DownloadViewModel download, ContainerViewModel container)
        {
            if (download != null)
            {
                long dlSize = download.FileSize.OriginData > 0 ? download.FileSize.OriginData : download.DownloadedSize.OriginData;
                if (!container.IsMain && !container.CanAcceptDownload(dlSize, out string? reason, existingNode: download))
                {
                    LogManager.Log(MessageLevel.Warning, LogSection.Container, reason ?? $"Container {container.Name} cannot accept download {download.DownloadName}");
                    return;
                }

                ContainerViewModel? _container = download.ContainerId != -1 && ContainerExist(download.ContainerId)
                    ? GetContainer(download.ContainerId)
                    : null;
                if (_container != null)
                {
                    if (!_container.IsMain)
                    {
                        bool deleted = _container.DeleteDownload(download);
                        if (!deleted)
                            download.ContainerId = -1;
                    }
                    if (!container.IsMain)
                    {
                        container.AddDownload(download, true);
                    }
                    else
                    {
                        download.ContainerId = container.Id;
                        container.AddCombinedViewNode(download);
                        DownloadManager.UpdateDownload(download);
                    }
                }
                else
                {
                    LogManager.Log(MessageLevel.Error, LogSection.Database, $"fail to move download {download.DownloadName}: download is not in any container");
                }
            }
        }
        #endregion

        #region ContainerRepo
        public static BsonValue? SaveNewContainer(ContainerViewModel viewModel)
        {
            try
            {
                if (viewModel != null)
                {
                    return LitedbRepo<ContainerViewModel>.Add(viewModel, LitedbRepo<ContainerViewModel>.ContainerColName);
                }
                return null;
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Database, $"Fail to Save Container in DB: {ex.Message}");
                return null;
            }
        }

        public static void UpdateContainer(ContainerViewModel viewModel)
        {
            if (viewModel.Serialized_id == null)
                viewModel.Serialized_id = new BsonValue(Guid.NewGuid());
            lock (viewModel)
            {
                try
                {
                    LitedbRepo<ContainerViewModel>.Update(viewModel.Serialized_id, viewModel, LitedbRepo<ContainerViewModel>.ContainerColName);
                }
                catch (Exception ex)
                {
                    LogManager.Log(MessageLevel.Error, LogSection.Database, $"fail to Update container: {ex.Message}");
                }
            }
        }

        public static void RemoveContainer(BsonValue? id)
        {
            if (id != null)
            {
                try
                {
                    LitedbRepo<ContainerViewModel>.Remove(id, LitedbRepo<ContainerViewModel>.ContainerColName);
                }
                catch (Exception ex)
                {
                    LogManager.Log(MessageLevel.Error, LogSection.Database, $"Fail to Remove container: {ex.Message}");
                }
            }
            else
            {
                LogManager.Log(MessageLevel.Error, LogSection.Database, $"Fail to remove container: Container SID was null");
            }
        }

        public static void ClearContainers()
        {
            try
            {
                LitedbRepo<ContainerViewModel>.RemoveAll(LitedbRepo<ContainerViewModel>.ContainerColName);
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Database, $"Fail to CleanUp Containers: {ex.Message}");
            }
        }

        public static void LoadContainers()
        {
            List<ContainerViewModel> _containers = LitedbRepo<ContainerViewModel>.Get(LitedbRepo<ContainerViewModel>.ContainerColName).OrderBy((i) => i.Id).ToList();
            try
            {
                if (_containers != null && _containers.Count != 0)
                {
                    foreach (ContainerViewModel container in _containers)
                    {
                        ContainerViewModel viewModel = LoadContainer(container);
                        if (viewModel.IsMain)
                        {
                            MainContainer = viewModel;
                            ChooseContainer(viewModel.Id);
                        }
                        else if (viewModel.StartConditionInfo.StartMode == ContainerStartMode.AbsoluteTime)
                        {
                            if (viewModel.StartConditionInfo.StartIn > DateTime.Now)
                                viewModel.ArmSchedule();
                            else
                            {
                                viewModel.StartConditionInfo.StartMode = ContainerStartMode.Instant;
                                UpdateContainer(viewModel);
                            }
                        }
                        else if (viewModel.StartConditionInfo.StartMode == ContainerStartMode.RelativeTime)
                        {
                            if (viewModel.StartConditionInfo.StartAt > TimeSpan.Zero)
                                viewModel.ArmSchedule();
                            else
                            {
                                viewModel.StartConditionInfo.StartMode = ContainerStartMode.Instant;
                                UpdateContainer(viewModel);
                            }
                        }
                    }
                }
                else
                {
                    MainContainer = CreateContainer(MainContainerName);
                    MainContainer.IsMain = true;
                    UpdateContainer(MainContainer);
                    ChooseContainer(MainContainer.Id);
                }
            }
            catch (Exception ex)
            {
                LogManager.Log(MessageLevel.Error, LogSection.Container, $"fail to Load containers: {ex.Message}");
            }
        }
        #endregion
    }
}
