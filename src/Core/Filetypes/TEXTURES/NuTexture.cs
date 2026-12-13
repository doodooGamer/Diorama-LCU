﻿using Avalonia.Input;
using Diorama.Core.Filetypes.GSC.Components;
using OpenTK.Graphics.OpenGL4;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using System.Text;
using System.Threading.Tasks;

namespace Diorama.Core.Filetypes.TEXTURES
{
    public class NuTexture : ISchemaSerializable
    {
        public NuTexGenHdr Header;

        public long Offset;
        public uint Size;

        public int HeaderSize = 124;

        public int Width;
        public int Height;

        public int MipCount;

        public uint FourCC;

        public uint Discriminator1;
        public uint Discriminator2;

        public bool IsCubemap;
        public bool HasVolume;

        public byte[] ImageHeader;
        public byte[] Data;
        public byte[] AdditionalData;

        public bool IsCompressed = true;

        public uint Dx10Format;

        internal int Calculate(RawFile file)
        {
            long startPos = file.Position;
            Debug.Assert(file.ReadString(4) == "DDS ");

            file.Seek(8, SeekOrigin.Current);

            Height = file.ReadInt();
            Width = file.ReadInt();

            if (Width == 0)
            {
                Console.WriteLine();
            }

            file.Seek(8, SeekOrigin.Current);

            MipCount = Math.Max(file.ReadInt(), 1);

            file.Seek(52, SeekOrigin.Current);

            FourCC = file.ReadUInt();

            file.Seek(20, SeekOrigin.Current);

            uint caps = file.ReadUInt();
            uint caps2 = file.ReadUInt();

            Discriminator1 = file.ReadUInt();
            Discriminator2 = file.ReadUInt();

            file.Seek(4, SeekOrigin.Current);

            IsCubemap = (caps2 & 0x00000200) != 0;
            HasVolume = (caps2 & 0x00400000) != 0;

            int blockSize;

            switch (FourCC)
            {
                case 0x31545844: // DXT1
                    blockSize = 8;
                    break;
                case 0x33545844: // DXT3
                case 0x35545844: // DXT5
                    blockSize = 16;
                    break;
                case 0x30315844: // DX10
                    HeaderSize += 20;
                    Dx10Format = file.ReadUInt();
                    file.Seek(16, SeekOrigin.Current);
                    IsCompressed = false;
                    blockSize = 4;
                    //blockSize = 16; // safe default for BC formats
                    break;
                case 0x74:
                    IsCompressed = false;
                    blockSize = 16;
                    break;
                default:
                    IsCompressed = false;
                    blockSize = 4; // assume RGBA8
                    break;
            }

            int totalDataSize = 0;

            if (Width > 0 && Height > 0)
            {
                for (int mip = 0; mip < MipCount; mip++)
                {
                    int w = Math.Max(1, Width >> mip);
                    int h = Math.Max(1, Height >> mip);

                    if (IsCompressed)
                    {
                        int bw = (w + 3) / 4;
                        int bh = (h + 3) / 4;
                        totalDataSize += bw * bh * blockSize;
                    }
                    else
                    {
                        totalDataSize += w * h * blockSize;
                    }
                }
            }

            if (IsCubemap)
                totalDataSize *= 6;

            file.Seek(startPos, SeekOrigin.Begin);
            ImageHeader = file.ReadArray(4 + HeaderSize);
            Data = file.ReadArray(totalDataSize);

            int additionalDataSize = 0;
            if (HasVolume)
            {
                additionalDataSize = file.ReadInt(true);
                if (additionalDataSize % 4 != 0)
                {
                    Console.WriteLine("Unexpected cubemap size!!!");
                }

                AdditionalData = file.ReadArray(additionalDataSize);
            }

            return 4 + HeaderSize + totalDataSize + additionalDataSize;
        }

        // LCU legacy NXG_TEXTURES v1 embedded DDS headers use a proprietary
        // signature in DDS_HEADER.dwCaps4. The original LCU textures contain
        // the little-endian bytes "NU2T" at offset 120 in the DDS header.
        // Standard DDS files normally leave this field zero.
        public void ApplyLegacyLcuDdsSignature()
        {
            const uint LegacyLcuCaps4 = 0x5432554E; // "NU2T" when written little-endian

            if (ImageHeader == null || ImageHeader.Length < 124)
            {
                throw new System.IO.InvalidDataException(
                    "Cannot apply the LCU DDS signature because the imported DDS header is incomplete.");
            }

            // Match the values observed in the original LCU v1 embedded DDS images.
            Discriminator1 = 0;
            Discriminator2 = LegacyLcuCaps4;

            // ImageHeader includes the four-byte "DDS " magic; caps3/caps4 are
            // therefore at offsets 116 and 120 in this array as well.
            Array.Clear(ImageHeader, 116, 4);
            ImageHeader[120] = (byte)'N';
            ImageHeader[121] = (byte)'U';
            ImageHeader[122] = (byte)'2';
            ImageHeader[123] = (byte)'T';
        }

        public static NuTexture Load(RawFile file, NuTexGenHdr header)
        {
            // This overload loads a standalone DDS file selected by the user.
            // It is not a GSC schema block, so NuTexture.Handle(schema, 0)
            // does not invoke Calculate() and leaves FourCC, dimensions,
            // mip count, image header, and pixel data uninitialized.
            NuTexture texture = new NuTexture
            {
                Header = header
            };

            texture.Calculate(file);
            header.Level = (uint)texture.MipCount;
            return texture;
        }

        public static NuTexture Load(string filePath, NuTexGenHdr header)
        {
            using (RawFile file = new RawFile(filePath))
            {
                return Load(file, header);
            }
        }

        public void Handle(SchemaSerializer schema, uint parentVersion)
        {
            if (schema.Writing)
            {
                // A legacy LCU v1 image with no Path and no external ResourceId
                // cannot carry an embedded DDS payload: the reader uses the same
                // fields to decide whether to consume image bytes. Fail explicitly
                // rather than silently dropping a newly imported DDS image.
                if (parentVersion == 1 &&
                    string.IsNullOrWhiteSpace(Header.Path) &&
                    Header.ResourceId <= 0 &&
                    Data != null &&
                    Data.Length > 0)
                {
                    throw new System.IO.InvalidDataException(
                        $"Texture '{Header.Name}' has DDS image data but no legacy .nut Path. " +
                        "Assign a non-empty Path before saving the LCU texture archive.");
                }

                // Match the same version-dependent payload test used by the reader.
                // Older texture sets (version 1) serialize Path, not Name. NuTexGenHdr.Name
                // therefore remains at its default value ("UnnamedImage") even when the
                // texture has no embedded image payload. Checking Name alone attempts to
                // write a null ImageHeader and causes a NullReferenceException.
                bool hasImagePayload =
                    (parentVersion > 1 && !string.IsNullOrEmpty(Header.Name)) ||
                    (parentVersion == 1 && !string.IsNullOrEmpty(Header.Path));

                if (hasImagePayload)
                {
                    if (ImageHeader == null || Data == null)
                    {
                        throw new System.IO.InvalidDataException(
                            $"Texture '{Header.Name}' (path '{Header.Path}') is marked as containing image data, " +
                            "but its image header or pixel data was not loaded. Reopen the texture source or replace the texture before saving.");
                    }

                    schema.HandleArray(ref ImageHeader, ImageHeader.Length);
                    schema.HandleArray(ref Data, Data.Length);
                }
            }
            else
            {
                if ((parentVersion > 1 && Header.Name != string.Empty) || (parentVersion == 1 && Header.Path != string.Empty))
                {
                    Size = (uint)Calculate(schema.File);
                }
            }
        }
    }
}
