using System.Collections.Generic;
using System.IO;
using System.Linq;
using BnsBinTool.Core.Models;

namespace BnsBinTool.Core.Serialization
{
    public interface ITableWriter
    {
        void WriteTo(BinaryWriter writer, Table table, bool is64Bit);
    }

    public class TableWriter : ITableWriter
    {
        // 16384, not ushort.MaxValue: the REAL client's own bins pack every compressed block to just
        // under 16384 decompressed bytes (measured via verify-compressed across all 39,308 blocks of
        // the real datafile.bin: 16256..16382, ~100 records each). The engine's lazy-decompression
        // buffer is evidently 16KB -- 65535-byte blocks decompress to truncated/garbled records
        // in-game (invisible hotbar skills / vendor items / broken instances) even though this
        // project's own reader (65KB buffer) reads them fine.
        public static int GlobalCompressionBlockSize = 16384;
        private readonly RecordCompressedWriter _recordCompressedWriter;
        private readonly RecordUncompressedWriter _recordUncompressedWriter;

        public TableWriter(int compressionBlockSize = -1)
        {
            if (compressionBlockSize == -1)
                compressionBlockSize = GlobalCompressionBlockSize;

            _recordCompressedWriter = new RecordCompressedWriter(compressionBlockSize);
            _recordUncompressedWriter = new RecordUncompressedWriter();
        }

        public void WriteTo(BinaryWriter writer, Table table, bool is64Bit)
        {
            if (table is LazyTable {LoadedRecords: false} lazyBnsTable)
            {
                using var stream = lazyBnsTable.Source.CreateStream();

                writer.Write(table.ElementCount);
                writer.Write(table.Type);
                writer.Write(table.MajorVersion);
                writer.Write(table.MinorVersion);
                writer.Write(table.Size);
                writer.Write(table.IsCompressed);

                stream.Seek(12, SeekOrigin.Begin);

                stream.CopyTo(writer.BaseStream);

                return;
            }

            writer.Write(table.ElementCount);
            writer.Write(table.Type);
            writer.Write(table.MajorVersion);
            writer.Write(table.MinorVersion);

            if (table.IsCompressed)
                WriteCompressed(writer, table);
            else
                WriteLoose(writer, table, is64Bit);
        }

        private void WriteCompressed(BinaryWriter writer, Table table)
        {
            var recordCompressedWriter = _recordCompressedWriter;
            recordCompressedWriter.BeginWrite(writer);

            foreach (var record in table.Records.OrderBy(x => x.RecordVariationId).ThenBy(x => x.RecordId))
            {
                recordCompressedWriter.WriteRecord(writer, record.Data, record.StringLookup.Data);
            }

            recordCompressedWriter.EndWrite(writer);
        }

        private void WriteLoose(BinaryWriter writer, Table table, bool is64Bit)
        {
            _recordUncompressedWriter.SetRecordCountOffset(table.RecordCountOffset);
            _recordUncompressedWriter.BeginWrite(writer, is64Bit && !table.IsCompressed && table.ElementCount == 1);

            // AutoKey tables (ElementCount==1) get their record ids from walk POSITION, and the
            // official compiler merge-sorts them by id ACROSS subtable files (verified 2026-09-01
            // against the real client bins: 79/80 keyed AutoKey records strictly id-ascending;
            // user-command's command.xml spans ids 1..586 interleaved with the social/emoticon/
            // system-social ranges, so per-file concatenation scrambled every command past the
            // first subtable boundary -- the missing /roll, /dice and emote commands). Same
            // (variation, id) order WriteCompressed already uses. Associative tables
            // (ElementCount==2) keep source order instead: 78/165 real records are NOT
            // id-sorted there, so sorting them would corrupt the walk.
            IEnumerable<Record> records = table.Records;
            if (table.ElementCount == 1)
                records = records.OrderBy(x => x.RecordVariationId).ThenBy(x => x.RecordId);

            foreach (var record in records)
            {
                _recordUncompressedWriter.WriteRecord(writer, record.Data);
            }

            _recordUncompressedWriter.EndWrite(writer, table.Padding,
                table.Records.Count == 0
                    ? new MemoryStream()
                    : new MemoryStream(table.Records.First().StringLookup.Data));
        }
    }
}