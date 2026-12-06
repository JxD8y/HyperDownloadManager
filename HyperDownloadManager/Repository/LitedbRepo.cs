using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using LiteDB;

namespace HyperDownloadManager.Repository
{
    internal static class LitedbSync
    {
        public static readonly object DbLock = new object();
    }

    public static class LitedbRepo<T>
    {
        public const string DownloadsColName = "Downloads";
        public const string ContainerColName = "Containers";
        public const string ThemeSettingsColName = "ThemeSettings";
        public const string NetSettingsColName = "NetSettings";
        public const string GeneralSettingsColName = "GeneralSettings";

        private static string GetDbPath()
        {
            return System.IO.Path.Combine(PathManager.GetPathDirectoryInfo("DataBase"), "DeepDownloads.db");
        }

        public static BsonValue? Add(T entity, string ColName)
        {
            if (entity == null)
                throw new ArgumentNullException(nameof(entity));

            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                var coll = db.GetCollection<T>(ColName);
                coll.EnsureIndex("id");
                return coll.Insert(entity);
            }
        }

        public static List<T> Get(string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                var coll = db.GetCollection<T>(ColName);
                return coll.FindAll().ToList();
            }
        }

        public static T? Get(string ColName, int id)
        {
            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                var coll = db.GetCollection<T>(ColName);
                return coll.FindById(id);
            }
        }

        public static void Remove(BsonValue id, string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                var coll = db.GetCollection<T>(ColName);
                coll.Delete(id);
            }
        }

        public static void RemoveAll(string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                db.DropCollection(ColName);
            }
        }

        public static void Update(BsonValue id, T entity, string ColName)
        {
            lock (LitedbSync.DbLock)
            {
                using var db = new LiteDatabase(GetDbPath());
                var coll = db.GetCollection<T>(ColName);
                coll.Update(id, entity);
            }
        }
    }
}
