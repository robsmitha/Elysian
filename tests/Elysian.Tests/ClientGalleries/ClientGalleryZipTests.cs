using System.Buffers.Binary;
using System.IO.Compression;
using Elysian.Application.Features.ClientGalleries;
using Xunit.Abstractions;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Runs by itself, so that what it measures of memory is its own
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class ZipStreamingCollection
    {
        public const string Name = "ZIP streaming";
    }

    /// <summary>
    /// The ZIP of a set or a gallery, with no database and no storage: that a part can be written straight
    /// onto a stream that can't seek, opens afterwards with every byte in place, and takes the same small
    /// amount of memory however big it is. Then the plan: names, folders and where parts are cut.
    /// </summary>
    [Collection(ZipStreamingCollection.Name)]
    public sealed class ClientGalleryZipTests(ITestOutputHelper output)
    {
        private static readonly DateTimeOffset Taken = new(2026, 6, 14, 16, 30, 0, TimeSpan.Zero);

        /// <summary>
        /// A destination like a blob being uploaded: written from start to end, never read, never sought.
        /// It counts what arrives, and keeps the start and the end to look at.
        /// </summary>
        private sealed class Sink(Stream? keep = null) : Stream
        {
            private const int TailSize = 64 * 1024;
            private readonly byte[] tail = new byte[TailSize];

            public long Written { get; private set; }
            public byte[] Head { get; private set; } = [];

            public byte[] Tail()
            {
                var length = (int)Math.Min(Written, TailSize);
                var result = new byte[length];
                for (var i = 0; i < length; i++)
                {
                    result[i] = tail[(int)((Written - length + i) % TailSize)];
                }
                return result;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                keep?.Write(buffer);
                if (Head.Length < 64)
                {
                    Head = [.. Head, .. buffer[..Math.Min(buffer.Length, 64 - Head.Length)]];
                }
                foreach (var value in buffer)
                {
                    tail[(int)(Written++ % TailSize)] = value;
                }
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Write(buffer.Span);
                return ValueTask.CompletedTask;
            }
        }

        /// <summary>
        /// A file of any size that is never held anywhere: its bytes are worked out as they are read
        /// </summary>
        private sealed class Generated(long length, int seed) : Stream
        {
            private long position;

            public static byte At(long position, int seed) => (byte)((position * 31 + seed * 17 + (position >> 9)) & 0xff);

            public static uint Checksum(long length, int seed)
            {
                uint crc = 0;
                var buffer = new byte[64 * 1024];
                for (long done = 0; done < length;)
                {
                    var count = (int)Math.Min(buffer.Length, length - done);
                    for (var i = 0; i < count; i++)
                    {
                        buffer[i] = At(done + i, seed);
                    }
                    crc = Crc32.Append(crc, buffer.AsSpan(0, count));
                    done += count;
                }
                return crc;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                var count = (int)Math.Min(buffer.Length, length - position);
                for (var i = 0; i < count; i++)
                {
                    buffer[i] = At(position + i, seed);
                }
                position += count;
                return count;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));
        }

        private static ClientGalleryZipSource Source(string fileName, long bytes = 0, long? crc = null, string? folder = null, Guid? folderKey = null) =>
            new(Guid.NewGuid(), folder, folderKey ?? Guid.Empty, fileName, ClientGalleryZip.Originals, $"test/{Guid.NewGuid():D}/{Guid.NewGuid():D}/original", bytes, crc, Taken);

        // ---- The proof that a part can be streamed

        [Fact]
        public async Task A_part_written_onto_a_stream_that_cant_seek_opens_with_every_byte_in_place()
        {
            // Sizes around the copy buffer and a block of a blob, an empty file, and two files of one name
            long[] sizes = [0, 1, 128 * 1024 - 1, 128 * 1024, 128 * 1024 + 1, 3_000_000, 9_000_000];
            var files = ClientGalleryZip.Name([.. sizes.Select((size, i) => Source(i < 2 ? "DSC_0042.jpg" : $"IMG_{i}.CR3", size, Generated.Checksum(size, i)))]);
            var kept = new MemoryStream();
            var sink = new Sink(kept);

            var written = await ClientGalleryZip.WritePartAsync(sink, files, (file, _) =>
                Task.FromResult<Stream?>(new Generated(file.Bytes, files.ToList().IndexOf(file))));

            Assert.Equal(new ClientGalleryZipWritten(sizes.Length, 0, sizes.Sum()), written);
            Assert.Equal(kept.Length, sink.Written);

            kept.Position = 0;
            using var zip = new ZipArchive(kept, ZipArchiveMode.Read);
            Assert.Equal(["DSC_0042.jpg", "DSC_0042 (2).jpg", "IMG_2.CR3", "IMG_3.CR3", "IMG_4.CR3", "IMG_5.CR3", "IMG_6.CR3"], zip.Entries.Select(e => e.FullName));
            for (var i = 0; i < sizes.Length; i++)
            {
                var entry = zip.Entries[i];
                Assert.Equal(sizes[i], entry.Length);
                Assert.Equal(Generated.Checksum(sizes[i], i), entry.Crc32);
                Assert.Equal(Taken.UtcDateTime, entry.LastWriteTime.DateTime);

                using var read = entry.Open();
                var bytes = new MemoryStream();
                await read.CopyToAsync(bytes);
                var content = bytes.ToArray();
                Assert.Equal(sizes[i], content.LongLength);
                for (var at = 0; at < content.Length; at++)
                {
                    if (content[at] != Generated.At(at, i))
                    {
                        Assert.Fail($"Byte {at} of {entry.FullName} is not the byte that was written");
                    }
                }
            }

            // Nothing was squeezed: the ZIP is the files plus a little bookkeeping for each
            Assert.InRange(sink.Written - sizes.Sum(), 1, sizes.Length * 400 + 2000);
        }

        [Fact]
        public async Task Hundreds_of_megabytes_are_written_with_memory_that_stays_flat()
        {
            const int fileCount = 30;
            const long fileBytes = 10L * 1024 * 1024;
            var checksum = Generated.Checksum(fileBytes, 7);
            var files = ClientGalleryZip.Name([.. Enumerable.Range(1, fileCount).Select(i => Source($"DSC_{i:0000}.jpg", fileBytes, checksum))]);
            var sink = new Sink();

            // Measured after a full collection each time a file is opened: what is really still held
            var before = GC.GetTotalMemory(forceFullCollection: true);
            var peak = before;
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

            var written = await ClientGalleryZip.WritePartAsync(sink, files, (_, _) =>
            {
                peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
                return Task.FromResult<Stream?>(new Generated(fileBytes, 7));
            });

            peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true));
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var total = fileCount * fileBytes;

            Assert.Equal(new ClientGalleryZipWritten(fileCount, 0, total), written);
            Assert.InRange(sink.Written, total, total + fileCount * 400 + 2000);

            var method = BinaryPrimitives.ReadUInt16LittleEndian(sink.Head.AsSpan(8, 2));
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(sink.Head.AsSpan(6, 2));
            output.WriteLine($"Wrote {sink.Written:N0} bytes for {total:N0} bytes of files ({fileCount} files of {fileBytes:N0}).");
            output.WriteLine($"Held memory: {before:N0} before, {peak:N0} at its highest ({peak - before:N0} more). Allocated in all: {allocated:N0}.");
            output.WriteLine($"First entry: method {method} (0 is stored, 8 is deflate), flags 0x{flags:x4} (bit 3 is a data descriptor).");

            // 315 MB went through; what was held at any moment grew by less than a part of one file
            Assert.InRange(peak - before, long.MinValue, 8L * 1024 * 1024);
            // And it was not built up and thrown away either: in all, a small fraction of what was written
            Assert.InRange(allocated, 0, total / 10);

            // An ordinary ZIP: the end record is the plain one, with no ZIP64 record before it
            var tail = sink.Tail();
            var end = tail.Length - 22;
            Assert.Equal(0x06054b50u, BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end, 4)));
            Assert.Equal(fileCount, BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10, 2)));
            Assert.NotEqual(0x07064b50u, BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end - 20, 4)));
            Assert.NotEqual(0xffffffffu, BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16, 4)));
        }

        [Fact]
        public async Task A_file_that_is_not_the_file_that_was_uploaded_stops_the_part()
        {
            var good = Generated.Checksum(5000, 1);
            var files = ClientGalleryZip.Name([Source("a.jpg", 5000, good), Source("b.jpg", 5000, good + 1), Source("c.jpg", 5000, good)]);

            var thrown = await Assert.ThrowsAsync<ClientGalleryZipException>(() => ClientGalleryZip.WritePartAsync(new Sink(), files,
                (file, _) => Task.FromResult<Stream?>(new Generated(file.Bytes, 1))));

            // It names the place in storage, which holds nothing anyone typed
            Assert.Contains(files[1].Blob, thrown.Message);
            Assert.DoesNotContain("b.jpg", thrown.Message);
        }

        [Fact]
        public async Task A_file_that_is_gone_is_left_out_and_one_with_no_checksum_is_taken_as_it_is()
        {
            var files = ClientGalleryZip.Name([Source("a.jpg", 100), Source("gone.jpg", 100), Source("c.jpg", 100)]);
            var kept = new MemoryStream();

            var written = await ClientGalleryZip.WritePartAsync(new Sink(kept), files,
                (file, _) => Task.FromResult<Stream?>(file.Name == "gone.jpg" ? null : new Generated(100, 3)));

            Assert.Equal(new ClientGalleryZipWritten(2, 1, 200), written);
            kept.Position = 0;
            using var zip = new ZipArchive(kept, ZipArchiveMode.Read);
            Assert.Equal(["a.jpg", "c.jpg"], zip.Entries.Select(e => e.FullName));
        }

        // ---- Names

        [Fact]
        public void Names_that_would_collide_are_told_apart_the_way_a_file_manager_does()
        {
            var files = ClientGalleryZip.Name(
            [
                Source("DSC_0042.jpg"), Source("dsc_0042.JPG"), Source("DSC_0042.jpg"), Source("DSC_0042 (2).jpg"), Source("notes"), Source("notes"),
                Source("../../etc/passwd"), Source("a<b>:c?.jpg"), Source(""), Source("   "),
            ]);

            Assert.Equal(
            [
                "DSC_0042.jpg", "dsc_0042 (2).JPG", "DSC_0042 (3).jpg", "DSC_0042 (2) (2).jpg", "notes", "notes (2)",
                "etcpasswd", "abc.jpg", "photo-9", "photo-10",
            ], files.Select(f => f.Name));
            Assert.Equal(files.Count, files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void The_web_size_is_named_as_a_JPEG_whatever_was_uploaded()
        {
            var files = ClientGalleryZip.Name([Source("IMG_1.CR3"), Source("IMG_1.jpg"), Source("IMG_2.heic")], ".jpg");

            Assert.Equal(["IMG_1.jpg", "IMG_1 (2).jpg", "IMG_2.jpg"], files.Select(f => f.Name));
        }

        [Fact]
        public void Photos_go_in_a_folder_for_their_set_and_a_name_is_only_taken_inside_its_own_folder()
        {
            var (ceremony, party, second, unnamed, hostile) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var files = ClientGalleryZip.Name(
            [
                Source("1.jpg", folder: "Ceremony", folderKey: ceremony), Source("1.jpg", folder: "Ceremony", folderKey: ceremony),
                Source("1.jpg", folder: "Party", folderKey: party), Source("1.jpg", folder: "party", folderKey: second),
                Source("1.jpg", folder: "  ", folderKey: unnamed), Source("1.jpg", folder: "../..\\up/Dr. Smith's", folderKey: hostile),
            ]);

            Assert.Equal(["Ceremony/1.jpg", "Ceremony/1 (2).jpg", "Party/1.jpg", "party (2)/1.jpg", "Set 4/1.jpg", "upDr  Smith's/1.jpg"],
                files.Select(f => f.Name));
            // Whatever a set is called, a name can't climb out of the ZIP or start at its root
            Assert.All(files, f => Assert.DoesNotContain("..", f.Name));
            Assert.All(files, f => Assert.Single(f.Name, '/'));
        }

        [Fact]
        public void A_ZIP_is_named_for_its_gallery_its_set_and_its_size()
        {
            Assert.Equal("Smith Wedding", ClientGalleryZip.ArchiveName("Smith Wedding", null, "original"));
            Assert.Equal("Smith Wedding - Ceremony (web size)", ClientGalleryZip.ArchiveName("Smith Wedding", "Ceremony", "web"));
            Assert.Equal("Dr  Smith  Co", ClientGalleryZip.ArchiveName("Dr. Smith / Co.", null, "original"));
            Assert.Equal("Photos - Set", ClientGalleryZip.ArchiveName("???", "<>", "original"));
            Assert.Equal(ClientGalleryZip.MaxArchiveName, ClientGalleryZip.ArchiveName(new string('a', 120), new string('b', 120), "original").Length);

            Assert.Equal("Smith Wedding.zip", ClientGalleryZip.PartFileName("Smith Wedding", 1, 1));
            Assert.Equal("Smith Wedding (2 of 5).zip", ClientGalleryZip.PartFileName("Smith Wedding", 2, 5));
        }

        // ---- Parts

        [Fact]
        public void Parts_are_cut_in_order_by_size_and_by_count()
        {
            ClientGalleryZipFile File(long bytes) => ClientGalleryZip.Name([Source("a.jpg", bytes)])[0];

            // By size: the next file starts a new part when it would pass the limit, and exactly at the limit fits
            var bySize = ClientGalleryZip.Plan([File(40), File(60), File(1), File(99), File(100), File(250), File(10)], 100, 900);
            Assert.Equal([[40, 60], [1, 99], [100], [250], [10]], bySize.Select(p => p.Files.Select(f => f.Bytes).ToArray()));
            Assert.Equal([1, 2, 3, 4, 5], bySize.Select(p => p.N));

            // By count: the web size has no sizes to go by
            var byCount = ClientGalleryZip.Plan([.. Enumerable.Range(0, 7).Select(_ => File(0))], 100, 3);
            Assert.Equal([3, 3, 1], byCount.Select(p => p.Files.Count));

            Assert.Empty(ClientGalleryZip.Plan([], 100, 3));
            Assert.Single(ClientGalleryZip.Plan([File(5)], 0, 0));
        }

        [Fact]
        public void No_part_can_be_planned_big_enough_to_need_ZIP64_whatever_the_setting_says()
        {
            ClientGalleryZipFile File(long bytes) => ClientGalleryZip.Name([Source("a.jpg", bytes)])[0];
            const long gigabyte = 1024L * 1024 * 1024;

            var parts = ClientGalleryZip.Plan([File(2 * gigabyte), File(gigabyte), File(gigabyte), File(2 * gigabyte)], long.MaxValue, int.MaxValue);

            Assert.Equal([[2 * gigabyte, gigabyte], [gigabyte, 2 * gigabyte]], parts.Select(p => p.Files.Select(f => f.Bytes).ToArray()));
            Assert.All(parts, p => Assert.True(p.Files.Sum(f => f.Bytes) <= ClientGalleryZip.HardPartLimit));
            Assert.True(ClientGalleryZip.HardPartLimit + 65_000 * 400L < uint.MaxValue);
            Assert.True(new Elysian.Infrastructure.Settings.ClientGallerySettings().ArchivePartMaxBytes <= ClientGalleryZip.HardPartLimit);
        }

        [Fact]
        public void A_plan_reads_back_as_it_was_written_and_a_broken_one_is_refused()
        {
            var id = Guid.NewGuid();
            var files = ClientGalleryZip.Name([Source("a.jpg", 10, 123), Source("b.jpg", 20)]);
            var manifest = new ClientGalleryZipManifest(id, "original", ClientGalleryZip.Plan(files, 15, 900));

            var back = ClientGalleryZipManifest.FromBytes(manifest.ToBytes());

            Assert.Equal((id, "original", 2), (back.ArchiveId, back.Size, back.Parts.Count));
            Assert.Equal(files, back.Parts.SelectMany(p => p.Files));
            Assert.ThrowsAny<Exception>(() => ClientGalleryZipManifest.FromBytes("not json"u8.ToArray()));
        }
    }
}
