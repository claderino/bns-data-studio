using System;
using System.IO;
using BnsBinTool.Core.Models;

namespace BnsBinTool.Core.Serialization
{
    public class DatafileWriter
    {
        public static DatafileWriter Default => new DatafileWriter(
            new NameTableWriter(),
            new TableWriter());

        private readonly INameTableWriter _nameTableWriter;
        private readonly ITableWriter _tableWriter;

        public DatafileWriter(
            INameTableWriter nameTableWriter,
            ITableWriter tableWriter)
        {
            _nameTableWriter = nameTableWriter;
            _tableWriter = tableWriter;
        }

        public void WriteTo(BinaryWriter writer, Datafile datafile)
        {
            var overwriteNameTableSize = datafile.WriteHeaderTo(writer,
                datafile.Tables.Count,
                datafile.NameTable?.Entries.Count ?? datafile.AliasCount, datafile.Is64Bit);

            if (datafile.NameTable == null)
                overwriteNameTableSize(datafile.AliasMapSize);

            // NOTE (2026-08-22): first tried changing the `Tables.Count > 10` gate below to "always write
            // the trie", reasoning that the real client's own localfile.bin (4 tables) reports a full 20 MiB
            // AliasMapSize via bnsinfo, matching datafile.bin. That broke reading: DatafileReader (see
            // DatafileReader.cs) gates *reading* the trie section behind the identical `ReadTableCount > 10`
            // check, so a from-scratch localfile.bin with the trie actually written was misread as having
            // table headers starting right after the file header, corrupting every table read after it.
            // Checked the real files' own byte math instead: real localfile.bin is 10,940,462 bytes total,
            // but header(99) + claimed AliasMapSize(21,457,369) + TotalTableSize(11,132,683) = 32,590,151 --
            // far larger than the actual file. The real file's header VALUES are nonzero (matching
            // datafile.bin's real trie) but the trie BYTES themselves are never physically present in
            // localfile.bin at all; only datafile.bin (>10 tables) carries them, and reader/writer agree on
            // that split. The real bug this project's from-scratch build had was leaving AliasMapSize/
            // AliasCount at 0 for localfile.bin instead of mirroring datafile.bin's real (nonzero) values in
            // the header while still skipping the physical trie bytes -- fixed below without touching the
            // physical write/read split at all.
            if (datafile.NameTable != null)
            {
                datafile.AliasCount = datafile.NameTable.Entries.Count;
                if (datafile.Tables.Count > 10)
                {
                    var oldPosition = writer.BaseStream.Position;
                    _nameTableWriter.WriteTo(writer, datafile.NameTable, datafile.Is64Bit);
                    var nameTableSize = writer.BaseStream.Position - oldPosition;
                    datafile.AliasMapSize = nameTableSize;
                    overwriteNameTableSize(nameTableSize);
                }
                else
                {
                    overwriteNameTableSize(datafile.AliasMapSize);
                }
            }

            foreach (var table in datafile.Tables)
            {
                _tableWriter.WriteTo(writer, table, datafile.Is64Bit);
            }

            writer.Flush();
        }
    }
}