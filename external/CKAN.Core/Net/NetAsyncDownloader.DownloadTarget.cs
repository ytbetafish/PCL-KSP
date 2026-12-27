using System;
using System.IO;
using System.Collections.Generic;

namespace CKAN
{
    public partial class NetAsyncDownloader
    {
        public abstract class DownloadTarget
        {
            public List<Uri> urls     { get; protected set; }
            public long      size     { get; protected set; }
            public string    mimeType { get; protected set; }

            protected DownloadTarget(List<Uri> urls,
                                     long      size     = 0,
                                     string    mimeType = "")
            {
                this.urls     = urls;
                this.size     = size;
                this.mimeType = mimeType;
            }

            // PCL-KSP：原版 DownloadWith(ResumingWebClient...) 已随 WebClient 下载实现一起移除，
            // 实际下载由 NetAsyncDownloader 转发给 PCL 下载引擎完成。
            public abstract long CalculateSize();

            public override string ToString() => string.Join(", ", urls);
        }

        public sealed class DownloadTargetFile : DownloadTarget
        {
            public string filename { get; private set; }

            public DownloadTargetFile(List<Uri> urls,
                                      string?   filename = null,
                                      long      size     = 0,
                                      string    mimeType = "")
                : base(urls, size, mimeType)
            {
                this.filename = filename ?? Path.GetTempFileName();
            }

            public DownloadTargetFile(Uri     url,
                                      string? filename = null,
                                      long    size     = 0,
                                      string  mimeType = "")
                : this(new List<Uri> { url }, filename, size, mimeType)
            {
            }

            public override long CalculateSize()
            {
                size = new FileInfo(filename).Length;
                return size;
            }

            public override string ToString() => $"{base.ToString()} => {filename}";
        }

        public sealed class DownloadTargetStream : DownloadTarget, IDisposable
        {
            public Stream contents { get; private set; }

            public DownloadTargetStream(List<Uri> urls,
                                        long      size     = 0,
                                        string    mimeType = "")
                : base(urls, size, mimeType)
            {
                contents = new MemoryStream();
            }

            public DownloadTargetStream(Uri    url,
                                        long   size     = 0,
                                        string mimeType = "")
                : this(new List<Uri> { url }, size, mimeType)
            {
            }

            public override long CalculateSize()
            {
                size = contents.Length;
                return size;
            }

            public void Dispose()
            {
                // Close the stream
                contents.Dispose();
            }
        }

    }
}