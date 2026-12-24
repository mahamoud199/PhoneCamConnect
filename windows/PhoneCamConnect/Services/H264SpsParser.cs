namespace PhoneCamConnect.Services;

/// Lightweight H.264 Annex-B Sequence Parameter Set (SPS, NAL type 7) parser.
/// Extracts exact coded/cropped frame dimensions directly from codec-config bytes
/// so the decoder always matches the real incoming resolution during live switches.
public static class H264SpsParser
{
    public static bool TryParseResolution(ReadOnlySpan<byte> annexB, out int width, out int height)
    {
        width = 0;
        height = 0;
        int pos = 0;
        while (pos < annexB.Length)
        {
            int startCodePos = FindStartCode(annexB, pos, out int startCodeLen);
            if (startCodePos < 0) break;
            int nalStart = startCodePos + startCodeLen;
            int nextStart = FindStartCode(annexB, nalStart, out _);
            int nalEnd = nextStart >= 0 ? nextStart : annexB.Length;

            if (nalEnd > nalStart)
            {
                int nalType = annexB[nalStart] & 0x1F;
                if (nalType == 7) // SPS
                {
                    if (ParseSpsPayload(annexB.Slice(nalStart + 1, nalEnd - nalStart - 1), out width, out height))
                        return true;
                }
            }
            pos = nalEnd;
        }
        return false;
    }

    public static bool ContainsSps(ReadOnlySpan<byte> annexB)
    {
        int pos = 0;
        while (pos < annexB.Length)
        {
            int startCodePos = FindStartCode(annexB, pos, out int startCodeLen);
            if (startCodePos < 0) break;
            int nalStart = startCodePos + startCodeLen;
            if (nalStart < annexB.Length && (annexB[nalStart] & 0x1F) == 7)
                return true;
            pos = nalStart + 1;
        }
        return false;
    }

    private static int FindStartCode(ReadOnlySpan<byte> data, int from, out int len)
    {
        for (int i = from; i <= data.Length - 3; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    len = 3;
                    return i;
                }
                if (i <= data.Length - 4 && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    len = 4;
                    return i;
                }
            }
        }
        len = 0;
        return -1;
    }

    private static bool ParseSpsPayload(ReadOnlySpan<byte> raw, out int width, out int height)
    {
        width = 0;
        height = 0;
        // Strip emulation prevention bytes (0x00 0x00 0x03 -> 0x00 0x00)
        var rbsp = new byte[raw.Length];
        int n = 0;
        int zeros = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            if (zeros == 2 && b == 3)
            {
                zeros = 0;
                continue;
            }
            rbsp[n++] = b;
            zeros = (b == 0) ? zeros + 1 : 0;
        }
        if (n < 4) return false;

        var br = new BitReader(rbsp.AsSpan(0, n));
        int profileIdc = br.ReadBits(8);
        _ = br.ReadBits(8); // constraint flags + reserved
        _ = br.ReadBits(8); // level_idc
        _ = br.ReadUE();    // seq_parameter_set_id

        int chromaFormatIdc = 1;
        bool separateColourPlane = false;
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chromaFormatIdc = br.ReadUE();
            if (chromaFormatIdc == 3)
                separateColourPlane = br.ReadBits(1) == 1;
            _ = br.ReadUE(); // bit_depth_luma_minus8
            _ = br.ReadUE(); // bit_depth_chroma_minus8
            _ = br.ReadBits(1); // qpprime_y_zero_transform_bypass_flag
            if (br.ReadBits(1) == 1) // seq_scaling_matrix_present_flag
            {
                int listCount = chromaFormatIdc != 3 ? 8 : 12;
                for (int i = 0; i < listCount; i++)
                {
                    if (br.ReadBits(1) == 1)
                    {
                        int sizeOfList = i < 6 ? 16 : 64;
                        int lastScale = 8, nextScale = 8;
                        for (int j = 0; j < sizeOfList; j++)
                        {
                            if (nextScale != 0)
                            {
                                int delta = br.ReadSE();
                                nextScale = (lastScale + delta + 256) % 256;
                            }
                            lastScale = nextScale == 0 ? lastScale : nextScale;
                        }
                    }
                }
            }
        }

        _ = br.ReadUE(); // log2_max_frame_num_minus4
        int picOrderCntType = br.ReadUE();
        if (picOrderCntType == 0)
        {
            _ = br.ReadUE(); // log2_max_pic_order_cnt_lsb_minus4
        }
        else if (picOrderCntType == 1)
        {
            _ = br.ReadBits(1); // delta_pic_order_always_zero_flag
            _ = br.ReadSE();    // offset_for_non_ref_pic
            _ = br.ReadSE();    // offset_for_top_to_bottom_field
            int numRef = br.ReadUE();
            for (int i = 0; i < numRef && i < 256; i++)
                _ = br.ReadSE();
        }

        _ = br.ReadUE();    // max_num_ref_frames
        _ = br.ReadBits(1); // gaps_in_frame_num_value_allowed_flag
        int picWidthInMbsMinus1 = br.ReadUE();
        int picHeightInMapUnitsMinus1 = br.ReadUE();
        int frameMbsOnlyFlag = br.ReadBits(1);
        if (frameMbsOnlyFlag == 0)
            _ = br.ReadBits(1); // mb_adaptive_frame_field_flag
        _ = br.ReadBits(1); // direct_8x8_inference_flag

        int cropLeft = 0, cropRight = 0, cropTop = 0, cropBottom = 0;
        if (br.ReadBits(1) == 1) // frame_cropping_flag
        {
            cropLeft = br.ReadUE();
            cropRight = br.ReadUE();
            cropTop = br.ReadUE();
            cropBottom = br.ReadUE();
        }

        if (br.Overflow) return false;

        int chromaArrayType = separateColourPlane ? 0 : chromaFormatIdc;
        int subWidthC = chromaArrayType is 1 or 2 ? 2 : 1;
        int subHeightC = chromaArrayType == 1 ? 2 : 1;
        int cropUnitX = chromaArrayType == 0 ? 1 : subWidthC;
        int cropUnitY = (chromaArrayType == 0 ? 1 : subHeightC) * (2 - frameMbsOnlyFlag);

        int rawW = (picWidthInMbsMinus1 + 1) * 16;
        int rawH = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1) * 16;
        width = rawW - (cropLeft + cropRight) * cropUnitX;
        height = rawH - (cropTop + cropBottom) * cropUnitY;
        return width is >= 160 and <= 4096 && height is >= 120 and <= 2160;
    }

    private ref struct BitReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _bytePos;
        private int _bitPos;
        public bool Overflow;

        public BitReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bytePos = 0;
            _bitPos = 0;
            Overflow = false;
        }

        public int ReadBits(int count)
        {
            int val = 0;
            for (int i = 0; i < count; i++)
            {
                if (_bytePos >= _data.Length)
                {
                    Overflow = true;
                    return 0;
                }
                int bit = (_data[_bytePos] >> (7 - _bitPos)) & 1;
                val = (val << 1) | bit;
                _bitPos++;
                if (_bitPos == 8)
                {
                    _bitPos = 0;
                    _bytePos++;
                }
            }
            return val;
        }

        public int ReadUE()
        {
            int zeros = 0;
            while (!Overflow && ReadBits(1) == 0 && zeros < 31)
                zeros++;
            if (zeros == 0) return 0;
            int suffix = ReadBits(zeros);
            return ((1 << zeros) - 1) + suffix;
        }

        public int ReadSE()
        {
            int ue = ReadUE();
            return (ue & 1) == 1 ? (ue + 1) / 2 : -(ue / 2);
        }
    }
}
