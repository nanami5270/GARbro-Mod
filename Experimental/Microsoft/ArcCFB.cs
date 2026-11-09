//! \file       ArcCFB.cs
//! \date       2026-10-26
//! \brief      Microsoft OLE2 CFB format.
//
// Copyright (C) 2026 by morkt
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.
//

// https://winprotocoldoc.z19.web.core.windows.net/MS-CFB/%5bMS-CFB%5d.pdf

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Text;
using GameRes.Utility;

namespace GameRes.Formats.Microsoft
{
    [Export(typeof(ArchiveFormat))]
    public class Ole2Opener : ArchiveFormat
    {
        public override string         Tag => "CFB";
        public override string Description => "Microsoft Compound File Binary format";
        public override uint     Signature => 0xE011CFD0;
        public override bool  IsHierarchic => true;
        public override bool      CanWrite => false;

        public override ArcFile TryOpen (ArcView file)
        {
            if (file.MaxOffset < 512 || file.View.ReadUInt32 (4) != 0xE11AB1A1)
                return null;
            
            var reader = new CfbReader (file);
            var dir = reader.Parse();

            if (null == dir || 0 == dir.Count)
                return null; 

            return new CfbArchive (file, this, dir, reader);
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            var carc = arc as CfbArchive;
            var reader = carc.CreateReader();
            uint sid = (uint)entry.Offset;

            if (entry.Size >= 0x1000)
                return reader.CreateFATStream (sid);

            // XXX avoid loading full MiniFAT chain?
            Stream input = reader.CreateFATStream (carc.MiniFATStartSectorID);
            input = new StreamRegion (input, sid * 64, entry.Size);
            return input;
        }
    }

    internal sealed class CfbReader
    {
        ArcView m_file;

        public uint        m_sect_size;
        public List<uint>  m_fat;
        public uint        m_minifat_start_sid;

        const uint MAXREGSECT = 0xFFFFFFFA;
        const uint DIFSECT    = 0xFFFFFFFC;
        const uint FATSECT    = 0xFFFFFFFD;
        const uint ENDOFCHAIN = 0xFFFFFFFE;
        const uint FREESECT   = 0xFFFFFFFF;

        public CfbReader (ArcView file)
        {
            m_file = file;
        }

        public List<Entry> Parse ()
        {
            if (m_file.View.ReadUInt64 (8) != 0 || m_file.View.ReadUInt64 (0x10) != 0) // CLSID
                return null;
            if (m_file.View.ReadUInt16 (0x18) != 0x3E) // minor version
                return null;
            if (m_file.View.ReadUInt16 (0x1C) != 0xFFFE) // byte order
                return null;
            
            ushort major_version = m_file.View.ReadUInt16 (0x1A);
            ushort sect_shift = m_file.View.ReadUInt16 (0x1E);
            if (major_version == 3 && sect_shift == 0x9)
                m_sect_size = 512;
            else if (major_version == 4 && sect_shift == 0xC)
                throw new NotImplementedException();
                // sector_size = 4096;
            else
                return null;

            if (m_file.View.ReadUInt16 (0x20) != 6) // mini sector shift
                return null;

            uint fatsect_count = m_file.View.ReadUInt32 (0x2C);
            uint first_dirsect_id = m_file.View.ReadUInt32 (0x30);

            if (m_file.View.ReadUInt32 (0x38) != 0x1000) // mini stream cut size
                return null;

            uint first_minifat_sect_id = m_file.View.ReadUInt32 (0x3C);
            uint minifat_sect_count = m_file.View.ReadUInt32 (0x40);
            uint first_difat_sect_id = m_file.View.ReadUInt32 (0x44);
            uint difat_sect_count = m_file.View.ReadUInt32 (0x48);

            int sect_count = (int)((m_file.MaxOffset + m_sect_size - 1) / m_sect_size);

            var difat = new List<uint> ();
            for (int i = 0x4C; i < 0x200; i += 4)
            {
                uint sid = m_file.View.ReadUInt32 (i);
                if (sid == ENDOFCHAIN || sid == FREESECT)
                    break;
                difat.Add (sid);
            }
            if (difat_sect_count > 0)
            {
                uint sid = first_difat_sect_id;
                for (int i = 0; i < difat_sect_count; i++)
                {
                    if (sid >= sect_count)
                        return null;
                    uint offset = GetSectorOffset (sid);
                    for (int j = 0; ; j += 4)
                    {
                        sid = m_file.View.ReadUInt32 (offset + j);
                        if (sid == ENDOFCHAIN || sid == FREESECT || j + 4 >= m_sect_size)
                            break;
                        difat.Add (sid);
                    }
                }
            }

            m_fat = new List<uint> (sect_count - 1);
            for (int i = 0; i < m_fat.Capacity; i++)
            {
                uint pos = GetSectorOffset (difat[i << 2 >> sect_shift]) + (uint)((i & (m_sect_size >> 2) - 1) << 2);
                m_fat.Add (m_file.View.ReadUInt32 (pos));
            }

            var input = CreateFATStream (first_dirsect_id);
            var dir = new List<Entry> ();
            for (int i = 0; i < input.Length; i += 128)
            {
                var name_buffer = input.ReadBytes (64);
                int name_length = input.ReadInt16();
                var name = Encoding.Unicode.GetString (name_buffer, 0, name_length).TrimEnd ('\0')/*.TrimStart ('\x05')*/;
                byte object_type = input.ReadUInt8();
                input.ReadUInt8(); // color flag
                input.ReadUInt32(); // left sibling ID
                input.ReadUInt32(); // right sibling ID
                input.ReadUInt32(); // child ID
                input.ReadBytes (16); // CLSID
                input.ReadUInt32(); // state bits
                input.ReadUInt64(); // creation time
                input.ReadUInt64(); // modified time
                uint sid = input.ReadUInt32();
                ulong size = input.ReadUInt64();

                if (object_type == 2) // stream object
                {
                    var entry = FormatCatalog.Instance.Create<Entry> (name);
                    entry.Offset = sid;
                    entry.Size = (uint)size;
                    dir.Add (entry);
                }
                else if (object_type == 5) // root storage object
                {
                    m_minifat_start_sid = sid;
                }
                else if (object_type == 1) // storage object
                {
                    // TODO implement RB-Tree
                }
                else if (object_type != 0)
                {
                    return null;
                }
            }

            return dir;
        }

        public BinMemoryStream CreateFATStream (uint sid)
        {
            var data = new List<byte> ();
            var vis = new HashSet<uint> ();
            while (true)
            {
                if (vis.Contains (sid))
                    return null;
                uint offset = GetSectorOffset (sid);
                uint size = Math.Min (m_sect_size, (uint)m_file.MaxOffset - offset);
                var buf = m_file.View.ReadBytes (offset, size);
                data.AddRange (buf);
                vis.Add (sid);
                sid = m_fat[(int)sid];
                if (sid > MAXREGSECT)
                    break;
            }
            return new BinMemoryStream (data.ToArray());
        }

        uint GetSectorOffset (uint sid)
        {
            return m_sect_size * (sid + 1);
        }
    }

    internal class CfbArchive : ArcFile
    {
        uint        m_sect_size;
        List<uint>  m_fat;

        public uint MiniFATStartSectorID { get; private set; }

        public CfbArchive (ArcView arc, ArchiveFormat impl, ICollection<Entry> dir, CfbReader reader)
            : base (arc, impl, dir)
        {
            m_sect_size = reader.m_sect_size;
            m_fat = reader.m_fat;
            MiniFATStartSectorID = reader.m_minifat_start_sid;
        }

        public CfbReader CreateReader ()
        {
            var reader = new CfbReader (File);
            reader.m_sect_size = m_sect_size;
            reader.m_fat = m_fat;
            return reader;
        }
    }
}
