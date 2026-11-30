using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Round
{
    internal sealed class Entry
    {
        internal readonly string Name;
        internal readonly List<Entry> Children;
        internal readonly Entry Parent;
        internal long Bytes, LogicalBytes;
        internal long AccessFileTime;
        internal bool Partial;
        internal Entry(string name, bool directory, Entry parent = null)
        {
            Name = name; Parent = parent;
            if (directory) Children = new List<Entry>();
        }
    }

    internal sealed class ScanResult
    {
        internal Entry Root;
        internal bool AccessDateOnly;
        /// <summary>Le dimensioni provengono dagli elenchi delle cartelle: i flussi alternativi non sono inclusi.</summary>
        internal bool FromDirectoryListing;
        internal long Files, Folders, Errors, Reparse, Duplicates;
        internal readonly List<string> Examples = new List<string>();
        internal readonly List<string> SkippedExamples = new List<string>();
    }

    internal sealed class Scanner
    {
        private const int LargeDirectoryFetch = 2;
        private const int FileBatchSize = 512;
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct FindData
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint SizeHigh, SizeLow, Reserved0, Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Alternate;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct StandardInfo
        {
            public long Allocation, EndOfFile;
            public uint Links;
            public byte DeletePending, Directory;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct FileId : IEquatable<FileId>
        {
            public ulong Volume, Low, High;
            public bool Equals(FileId other)
            {
                return Volume == other.Volume && Low == other.Low && High == other.High;
            }
            public override bool Equals(object other)
            {
                return other is FileId && Equals((FileId)other);
            }
            public override int GetHashCode()
            {
                unchecked { return (Volume.GetHashCode() * 397 ^ Low.GetHashCode()) * 397 ^ High.GetHashCode(); }
            }
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct LegacyInfo
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileEx(string path, int level, out FindData data, int search, IntPtr filter, int flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFile(IntPtr handle, out FindData data);
        [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out LegacyInfo info);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetStandard(SafeFileHandle file, int type, out StandardInfo info, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetId(SafeFileHandle file, int type, out FileId info, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetStreams(SafeFileHandle file, int type, IntPtr buffer, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetDirectoryInfo(SafeFileHandle directory, int type, IntPtr buffer, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformation(string root, IntPtr label, int labelSize, out uint serial, out uint maxName, out uint flags, IntPtr fs, int fsSize);

        private sealed class Folder
        {
            internal Entry Entry;
            internal string Path;
            internal Folder(string path, Entry entry) { Path = path; Entry = entry; }
        }

        private const int DirectoryBufferSize = 64 * 1024;
        private const int IdBothDirectoryInfo = 10, IdBothDirectoryRestartInfo = 11, FullDirectoryInfo = 14, FullDirectoryRestartInfo = 15;
        // 2 = FileIdBothDirectoryInfo, 1 = FileFullDirectoryInfo, 0 = FindFirstFileEx con apertura di ogni file.
        private int listingLevel = 2;
        private bool hardLinks;
        private readonly HashSet<long> seenIds = new HashSet<long>();
        private readonly ThreadLocal<IntPtr> listings = new ThreadLocal<IntPtr>(() => Marshal.AllocHGlobal(DirectoryBufferSize), true);
        private readonly HashSet<FileId> links = new HashSet<FileId>();
        private readonly ScanResult result = new ScanResult();
        private sealed class StreamBuffer
        {
            internal int Capacity = 4096;
            internal IntPtr Pointer = Marshal.AllocHGlobal(4096);
        }
        private readonly ThreadLocal<StreamBuffer> buffers = new ThreadLocal<StreamBuffer>(() => new StreamBuffer(), true);
        private bool namedStreams;
        private bool legacyIds;
        /// <summary>Apre ogni file per includere i flussi alternativi: più lento ma più preciso.</summary>
        internal bool MeasureEachFile { get; set; }
        internal volatile string Current = "";
        internal long Visited;

        internal ScanResult Run(string path, CancellationToken token)
        {
            string drive = Path.GetPathRoot(path);
            uint serial, maxName, flags;
            if (!GetVolumeInformation(drive, IntPtr.Zero, 0, out serial, out maxName, out flags, IntPtr.Zero, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            namedStreams = (flags & 0x40000) != 0;
            hardLinks = (flags & 0x00400000) != 0;
            if (MeasureEachFile) listingLevel = 0;
            var volume = new DriveInfo(drive);
            string format = volume.DriveFormat;
            legacyIds = String.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase);
            result.AccessDateOnly = format.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
            string longPath = path.StartsWith(@"\\") ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;
            result.Root = new Entry(path, true);
            var level = new List<Folder> { new Folder(longPath.TrimEnd('\\'), result.Root) };
            var order = new List<Entry>();
            int directoryWorkers = volume.DriveType == DriveType.Fixed ? 8 : 4;
            var options = new ParallelOptions { CancellationToken = token };
            try
            {
                while (level.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    options.MaxDegreeOfParallelism = Math.Min(level.Count == 1 ? 4 : directoryWorkers, Environment.ProcessorCount);
                    foreach (Folder folder in level) order.Add(folder.Entry);
                    var next = new ConcurrentBag<Folder>();
                    if (level.Count == 1)
                    {
                        Folder folder = level[0];
                        Current = DisplayPath(folder.Path);
                        ReadDirectory(folder, next, options, options.MaxDegreeOfParallelism > 1);
                    }
                    else
                    {
                        Parallel.ForEach(level, options, folder => {
                            Current = DisplayPath(folder.Path);
                            ReadDirectory(folder, next, options, false);
                        });
                    }
                    level = new List<Folder>(next);
                }
                for (int i = order.Count - 1; i >= 0; i--)
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var child in order[i].Children)
                    {
                        order[i].Bytes += child.Bytes;
                        order[i].Partial |= child.Partial;
                    }
                }
                result.FromDirectoryListing = listingLevel > 0;
                return result;
            }
            finally
            {
                foreach (StreamBuffer buffer in buffers.Values) Marshal.FreeHGlobal(buffer.Pointer);
                buffers.Dispose();
                foreach (IntPtr listing in listings.Values) Marshal.FreeHGlobal(listing);
                listings.Dispose();
            }
        }

        private static string DisplayPath(string path)
        {
            return path.StartsWith(@"\\?\UNC\") ? @"\\" + path.Substring(8) : path.Substring(4);
        }

        private void Error(Entry dir, string path, int code)
        {
            dir.Partial = true;
            Interlocked.Increment(ref result.Errors);
            lock (result.Examples)
            if (result.Examples.Count < 30)
                result.Examples.Add(DisplayPath(path) + "  ·  " + new Win32Exception(code).Message);
        }

        private struct FileToMeasure
        {
            internal string Name;
            internal long AccessTime;
        }

        private void ReadDirectory(Folder dir, ConcurrentBag<Folder> pending, ParallelOptions options, bool parallelFiles)
        {
            if (listingLevel > 0 && ReadListing(dir, pending, options)) return;
            ReadDirectoryByFile(dir, pending, options, parallelFiles);
        }

        /// <summary>
        /// Legge nomi e dimensioni allocate direttamente dall'elenco della cartella, con un solo handle per cartella.
        /// Restituisce false se il file system non supporta la classe di informazioni richiesta.
        /// </summary>
        private bool ReadListing(Folder dir, ConcurrentBag<Folder> pending, ParallelOptions options)
        {
            using (var handle = CreateFile(dir.Path, 0x1, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code != 2 && code != 3) Error(dir.Entry, dir.Path, code);
                    return true;
                }
                IntPtr buffer = listings.Value;
                bool first = true;
                int level = listingLevel;
                while (true)
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    if (first) level = listingLevel;
                    if (level == 0) return false;
                    int infoClass = level == 2
                        ? (first ? IdBothDirectoryRestartInfo : IdBothDirectoryInfo)
                        : (first ? FullDirectoryRestartInfo : FullDirectoryInfo);
                    if (!GetDirectoryInfo(handle, infoClass, buffer, DirectoryBufferSize))
                    {
                        int code = Marshal.GetLastWin32Error();
                        if (code == 18) return true;
                        if (first && (code == 87 || code == 124 || code == 50 || code == 1))
                        {
                            Interlocked.CompareExchange(ref listingLevel, level - 1, level);
                            continue;
                        }
                        Error(dir.Entry, dir.Path, code);
                        return true;
                    }
                    first = false;
                    int nameOffset = level == 2 ? 104 : 68;
                    int offset = 0;
                    while (true)
                    {
                        IntPtr record = buffer + offset;
                        int next = Marshal.ReadInt32(record, 0);
                        uint attributes = (uint)Marshal.ReadInt32(record, 56);
                        int nameBytes = Marshal.ReadInt32(record, 60);
                        if (nameBytes < 0 || offset + nameOffset + nameBytes > DirectoryBufferSize)
                            throw new IOException("Risposta del file system non valida.");
                        string name = Marshal.PtrToStringUni(record + nameOffset, nameBytes / 2);
                        if (name != "." && name != "..")
                            AddListed(dir, pending, record, name, attributes, level == 2);
                        if (next == 0) break;
                        if (next < nameOffset || offset + next >= DirectoryBufferSize)
                            throw new IOException("Risposta del file system non valida.");
                        offset += next;
                    }
                }
            }
        }

        private void AddListed(Folder dir, ConcurrentBag<Folder> pending, IntPtr record, string name, uint attributes, bool hasId)
        {
            Interlocked.Increment(ref Visited);
            long access = Marshal.ReadInt64(record, 16);
            if ((attributes & 0x400) != 0)
            {
                Interlocked.Increment(ref result.Reparse);
                lock (result.SkippedExamples)
                if (result.SkippedExamples.Count < 12) result.SkippedExamples.Add(DisplayPath(dir.Path + "\\" + name));
                return;
            }
            if ((attributes & 0x10) != 0)
            {
                var child = new Entry(name, true, dir.Entry) { AccessFileTime = access };
                dir.Entry.Children.Add(child);
                pending.Add(new Folder(dir.Path + "\\" + name, child));
                Interlocked.Increment(ref result.Folders);
                return;
            }
            if (hasId && hardLinks)
            {
                long id = Marshal.ReadInt64(record, 96);
                if (id != 0 && id != -1)
                    lock (seenIds)
                        if (!seenIds.Add(id)) { Interlocked.Increment(ref result.Duplicates); return; }
            }
            Interlocked.Increment(ref result.Files);
            dir.Entry.Children.Add(new Entry(name, false, dir.Entry) {
                Bytes = Marshal.ReadInt64(record, 48), LogicalBytes = Marshal.ReadInt64(record, 40), AccessFileTime = access });
        }

        private void ReadDirectoryByFile(Folder dir, ConcurrentBag<Folder> pending, ParallelOptions options, bool parallelFiles)
        {
            var batch = parallelFiles ? new List<FileToMeasure>(FileBatchSize) : null;
            FindData data;
            string pattern = dir.Path + @"\*";
            IntPtr search = FindFirstFileEx(pattern, 1, out data, 0, IntPtr.Zero, LargeDirectoryFetch);
            if (search == new IntPtr(-1) && Marshal.GetLastWin32Error() == 87)
                search = FindFirstFileEx(pattern, 1, out data, 0, IntPtr.Zero, 0);
            if (search == new IntPtr(-1))
            {
                int code = Marshal.GetLastWin32Error();
                if (code != 2) Error(dir.Entry, dir.Path, code);
                return;
            }
            try
            {
                do
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    if (data.Name == "." || data.Name == "..") continue;
                    Interlocked.Increment(ref Visited);
                    if ((data.Attributes & 0x400) != 0)
                    {
                        Interlocked.Increment(ref result.Reparse);
                        lock (result.SkippedExamples)
                        if (result.SkippedExamples.Count < 12) result.SkippedExamples.Add(DisplayPath(dir.Path + "\\" + data.Name));
                        continue;
                    }
                    if ((data.Attributes & 0x10) != 0)
                    {
                        var child = new Entry(data.Name, true, dir.Entry) { AccessFileTime = FileTime(data.Accessed) };
                        dir.Entry.Children.Add(child);
                        pending.Add(new Folder(dir.Path + "\\" + data.Name, child));
                        Interlocked.Increment(ref result.Folders);
                    }
                    else if (batch == null)
                    {
                        var entry = Measure(dir.Path + "\\" + data.Name, data.Name, FileTime(data.Accessed), dir.Entry);
                        if (entry != null) dir.Entry.Children.Add(entry);
                    }
                    else
                    {
                        batch.Add(new FileToMeasure { Name = data.Name, AccessTime = FileTime(data.Accessed) });
                        if (batch.Count == FileBatchSize) MeasureBatch(dir, batch, options);
                    }
                } while (FindNextFile(search, out data));
                int last = Marshal.GetLastWin32Error();
                if (last != 18) Error(dir.Entry, dir.Path, last);
            }
            finally { FindClose(search); }
            if (batch != null && batch.Count > 0) MeasureBatch(dir, batch, options);
        }

        private void MeasureBatch(Folder dir, List<FileToMeasure> batch, ParallelOptions options)
        {
            var measured = new Entry[batch.Count];
            Action<int> measure = i => {
                var file = batch[i];
                measured[i] = Measure(dir.Path + "\\" + file.Name, file.Name, file.AccessTime, dir.Entry);
            };
            if (batch.Count >= 64) Parallel.For(0, batch.Count, options, measure);
            else
                for (int i = 0; i < batch.Count; i++)
                {
                    options.CancellationToken.ThrowIfCancellationRequested();
                    measure(i);
                }
            foreach (Entry entry in measured)
                if (entry != null) dir.Entry.Children.Add(entry);
            batch.Clear();
        }

        private static long FileTime(System.Runtime.InteropServices.ComTypes.FILETIME time)
        {
            return ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;
        }

        private Entry Measure(string path, string name, long accessFileTime, Entry dir)
        {
            using (var file = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                StandardInfo info;
                if (file.IsInvalid || !GetStandard(file, 1, out info, 24))
                { Error(dir, path, Marshal.GetLastWin32Error()); return null; }
                FileId id = new FileId();
                if (info.Links > 1)
                {
                    if (!GetId(file, 18, out id, 24))
                    {
                        LegacyInfo old;
                        if (!legacyIds || !GetFileInformationByHandle(file, out old))
                        { Error(dir, path, Marshal.GetLastWin32Error()); return null; }
                        id.Volume = old.Volume;
                        id.Low = ((ulong)old.IndexHigh << 32) | old.IndexLow;
                    }
                    lock (links)
                    {
                        if (links.Contains(id)) { Interlocked.Increment(ref result.Duplicates); return null; }
                    }
                }
                long bytes = info.Allocation;
                if (namedStreams && !ReadAllocation(file, out bytes))
                { Error(dir, path, Marshal.GetLastWin32Error()); return null; }
                if (info.Links > 1)
                {
                    lock (links)
                    {
                        if (!links.Add(id)) { Interlocked.Increment(ref result.Duplicates); return null; }
                    }
                }
                Interlocked.Increment(ref result.Files);
                return new Entry(name, false, dir) { Bytes = bytes, LogicalBytes = info.EndOfFile, AccessFileTime = accessFileTime };
            }
        }

        private bool ReadAllocation(SafeFileHandle file, out long bytes)
        {
            bytes = 0;
            StreamBuffer buffer = buffers.Value;
            while (!GetStreams(file, 7, buffer.Pointer, buffer.Capacity))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 38) return true;
                if ((error != 234 && error != 122 && error != 24) || buffer.Capacity >= 16 * 1024 * 1024) return false;
                int next = buffer.Capacity * 2;
                buffer.Pointer = Marshal.ReAllocHGlobal(buffer.Pointer, new IntPtr(next));
                buffer.Capacity = next;
            }
            int offset = 0;
            while (true)
            {
                bytes = checked(bytes + Marshal.ReadInt64(buffer.Pointer, offset + 16));
                int next = Marshal.ReadInt32(buffer.Pointer, offset);
                if (next == 0) return true;
                if (next < 24 || next > buffer.Capacity - offset - 24)
                    throw new IOException("Risposta del file system non valida.");
                offset += next;
            }
        }
    }
}
