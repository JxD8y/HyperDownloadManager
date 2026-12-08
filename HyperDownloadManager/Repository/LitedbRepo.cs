using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB;

namespace HyperDownloadManager.Repository
{
    public static class LitedbSync
    {
        public static readonly object DbLock = new object();
        private static LiteDatabase? activeBatchDb;
        private static string? activeBatchPath;
        private static int batchDepth;

        public static IDisposable BeginBatch()
        {
            string dbPath = GetDbPath();
            lock (DbLock)
            {
                if (batchDepth == 0 || !string.Equals(activeBatchPath, dbPath, StringComparison.OrdinalIgnoreCase))
                {
                    activeBatchDb?.Dispose();
                    activeBatchDb = new LiteDatabase(dbPath);
                    activeBatchPath = dbPath;
                }
                batchDepth++;
            }
            return new BatchScope();
        }

        internal static string GetDbPath()
        {
            return System.IO.Path.Combine(PathManager.GetPathDirectoryInfo("DataBase"), "DeepDownloads.db");
        }

        internal static LiteDatabase AcquireDatabase(string dbPath, out bool shouldDispose)
        {
            if (batchDepth > 0 &&
                activeBatchDb != null &&
                string.Equals(activeBatchPath, dbPath, StringComparison.OrdinalIgnoreCase))
            {
                shouldDispose = false;
                return activeBatchDb;
            }

            shouldDispose = true;
            return new LiteDatabase(dbPath);
        }

        private sealed class BatchScope : IDisposable
        {
            private bool disposed;

            public void Dispose()
            {
                if (disposed)
                    return;
                disposed = true;

                lock (DbLock)
                {
                    if (batchDepth > 0)
                        batchDepth--;

                    if (batchDepth == 0)
                    {
                        try { activeBatchDb?.Dispose(); } catch { }
                        activeBatchDb = null;
                        activeBatchPath = null;
                    }
                }
            }
        }
    }

    public static class LitedbRepo<T>
    {
        public const string DownloadsColName = "Downloads";
        public const string ContainerColName = "Containers";
        public const string ThemeSettingsColName = "ThemeSettings";
        public const string NetSettingsColName = "NetSettings";
        public const string GeneralSettingsColName = "GeneralSettings";

        public static BsonValue? Add(T entity, string ColName)
        {
            if (entity == null)
                throw new ArgumentNullException(nameof(entity));

            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    var coll = db.GetCollection<T>(ColName);
                    coll.EnsureIndex("id");
                    return coll.Insert(entity);
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }

        public static List<T> Get(string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    var coll = db.GetCollection<T>(ColName);
                    return coll.FindAll().ToList();
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }

        public static T? Get(string ColName, int id)
        {
            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    var coll = db.GetCollection<T>(ColName);
                    return coll.FindById(id);
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }

        public static void Remove(BsonValue id, string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    var coll = db.GetCollection<T>(ColName);
                    coll.Delete(id);
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }

        public static void RemoveAll(string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    db.DropCollection(ColName);
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }

        public static void Update(BsonValue id, T entity, string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                string path = LitedbSync.GetDbPath();
                LiteDatabase db = LitedbSync.AcquireDatabase(path, out bool shouldDispose);
                try
                {
                    var coll = db.GetCollection<T>(ColName);
                    coll.Update(id, entity);
                }
                finally
                {
                    if (shouldDispose)
                        db.Dispose();
                }
            }
        }
    }
}
