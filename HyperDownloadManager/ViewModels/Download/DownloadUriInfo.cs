using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Permissions;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using HyperDownloadManager.Utils;
using HyperDownloadManager.ViewModels.DataUnit;

namespace HyperDownloadManager.ViewModels.Download
{
    public class DownloadUriInfo
    {
        public bool Resumable { get; set; }
        public UnitValue Size { get; set; }
        public Uri? Url { get; set; }
        public string? SourceUrl { get; set; }
        public BitmapSource? Icon { get; set; }
        public long Ping { get; set; }
        public string FileName { get; set; } = "";
        public string SaveDirectory { get; set; } = "";
        public string? ETag { get; set; }
        public DateTimeOffset? LastModified { get; set; }
        public bool HasKnownSize { get; set; }
        public string? ResolvedHeaders { get; set; }
        public DownloadUriInfo() { }
        public DownloadUriInfo(bool resumable,UnitValue size,Uri? url,BitmapSource? icon)
        {
            this.Resumable = resumable;
            this.Size = size;
            this.Url = url;
            this.Icon = icon;

            string parsedName = System.IO.Path.GetFileName(this.Url?.LocalPath) ?? "";
            this.FileName = string.IsNullOrWhiteSpace(parsedName) ? "download" : parsedName;
        }

    }
}
