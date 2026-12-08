namespace Matgate.Display.Video;

// A tiny H.264 stream made by hand: baseline profile, every macroblock I_PCM (the samples are in the stream as they are, no
// prediction, no transform - so what a decoder gives back is exactly what was put in), later pictures P slices that copy the
// last one (all macroblocks skipped) or replace single macroblocks. No encoder library is needed to make it, and no decoder
// can get it wrong by rounding.
//
// Public so that the tests of the viewers (ThixDesk, ThixGate) can feed their decoders with it. Two uses: OpenH264Decoder decodes one picture of it when a library is loaded (an unknown layout of the library's structures
// shows as a wrong size or wrong samples, and the library is refused), and the tests feed whole sequences to the decoder.
public sealed class H264PcmStream
{
    private const int MacroblockSize = 16;
    private const int FrameNumberBits = 4;

    private int _frameNumber;

    public H264PcmStream(int width, int height)
    {
        if (width < MacroblockSize || height < MacroblockSize || width % MacroblockSize != 0 || height % MacroblockSize != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "The picture is a whole number of 16 x 16 macroblocks.");
        }

        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    private int MacroblocksAcross => Width / MacroblockSize;

    private int MacroblockCount => MacroblocksAcross * (Height / MacroblockSize);

    // The parameter sets and a key picture whose planes are given (Y: Width x Height, U and V: half of it each way, rows without gaps).
    public byte[] KeyPicture(ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v)
    {
        _frameNumber = 0;
        var stream = new List<byte>();
        AppendNal(stream, 0x67, SequenceParameterSet());
        AppendNal(stream, 0x68, PictureParameterSet());

        var bits = new BitWriter();
        bits.UnsignedExp(0); // first_mb_in_slice
        bits.UnsignedExp(7); // slice_type: I, every slice of the picture
        bits.UnsignedExp(0); // pic_parameter_set_id
        bits.Bits(0, FrameNumberBits); // frame_num
        bits.UnsignedExp(0); // idr_pic_id
        bits.Bits(0, 1); // no_output_of_prior_pics_flag
        bits.Bits(0, 1); // long_term_reference_flag
        bits.SignedExp(0); // slice_qp_delta
        for (var macroblock = 0; macroblock < MacroblockCount; macroblock++)
        {
            bits.UnsignedExp(25); // mb_type I_PCM
            Samples(bits, macroblock, y, u, v);
        }

        AppendNal(stream, 0x65, bits.Finish());
        _frameNumber = 1;
        return [.. stream];
    }

    // A picture that is the last one again.
    public byte[] SamePicture() => Predicted([], default, default, default);

    // A picture that is the last one with these macroblocks (counted row by row) replaced by the samples of the given planes.
    public byte[] Changed(IReadOnlyCollection<int> macroblocks, ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v) =>
        Predicted(macroblocks, y, u, v);

    private byte[] Predicted(IReadOnlyCollection<int> replaced, ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v)
    {
        var bits = new BitWriter();
        bits.UnsignedExp(0); // first_mb_in_slice
        bits.UnsignedExp(5); // slice_type: P, every slice of the picture
        bits.UnsignedExp(0); // pic_parameter_set_id
        bits.Bits((uint)_frameNumber, FrameNumberBits);
        bits.Bits(0, 1); // num_ref_idx_active_override_flag
        bits.Bits(0, 1); // ref_pic_list_modification_flag_l0
        bits.Bits(0, 1); // adaptive_ref_pic_marking_mode_flag
        bits.SignedExp(0); // slice_qp_delta

        var skipped = 0;
        for (var macroblock = 0; macroblock < MacroblockCount; macroblock++)
        {
            if (!replaced.Contains(macroblock))
            {
                skipped++;
                continue;
            }

            bits.UnsignedExp((uint)skipped); // mb_skip_run
            skipped = 0;
            bits.UnsignedExp(5 + 25); // mb_type: I_PCM among a P slice's intra types
            Samples(bits, macroblock, y, u, v);
        }

        if (skipped > 0)
        {
            bits.UnsignedExp((uint)skipped);
        }

        var stream = new List<byte>();
        AppendNal(stream, 0x41, bits.Finish());
        _frameNumber = (_frameNumber + 1) % (1 << FrameNumberBits);
        return [.. stream];
    }

    // pcm_alignment_zero_bit up to the next byte, then 256 luma and two times 64 chroma samples.
    private void Samples(BitWriter bits, int macroblock, ReadOnlySpan<byte> y, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v)
    {
        bits.AlignWithZeros();
        var (column, row) = (macroblock % MacroblocksAcross * MacroblockSize, macroblock / MacroblocksAcross * MacroblockSize);
        for (var line = 0; line < MacroblockSize; line++)
        {
            for (var x = 0; x < MacroblockSize; x++)
            {
                bits.Bits(y[(row + line) * Width + column + x], 8);
            }
        }

        foreach (var plane in new[] { u.ToArray(), v.ToArray() })
        {
            for (var line = 0; line < MacroblockSize / 2; line++)
            {
                for (var x = 0; x < MacroblockSize / 2; x++)
                {
                    bits.Bits(plane[(row / 2 + line) * (Width / 2) + column / 2 + x], 8);
                }
            }
        }
    }

    private byte[] SequenceParameterSet()
    {
        var bits = new BitWriter();
        bits.Bits(66, 8); // profile_idc: baseline
        bits.Bits(0xC0, 8); // constraint_set0_flag and constraint_set1_flag
        bits.Bits(30, 8); // level_idc 3.0
        bits.UnsignedExp(0); // seq_parameter_set_id
        bits.UnsignedExp(FrameNumberBits - 4); // log2_max_frame_num_minus4
        bits.UnsignedExp(2); // pic_order_cnt_type: the order of decoding is the order of showing
        bits.UnsignedExp(1); // max_num_ref_frames
        bits.Bits(0, 1); // gaps_in_frame_num_value_allowed_flag
        bits.UnsignedExp((uint)MacroblocksAcross - 1); // pic_width_in_mbs_minus1
        bits.UnsignedExp((uint)(Height / MacroblockSize) - 1); // pic_height_in_map_units_minus1
        bits.Bits(1, 1); // frame_mbs_only_flag
        bits.Bits(1, 1); // direct_8x8_inference_flag
        bits.Bits(0, 1); // frame_cropping_flag
        bits.Bits(0, 1); // vui_parameters_present_flag
        return bits.Finish();
    }

    private static byte[] PictureParameterSet()
    {
        var bits = new BitWriter();
        bits.UnsignedExp(0); // pic_parameter_set_id
        bits.UnsignedExp(0); // seq_parameter_set_id
        bits.Bits(0, 1); // entropy_coding_mode_flag: CAVLC
        bits.Bits(0, 1); // bottom_field_pic_order_in_frame_present_flag
        bits.UnsignedExp(0); // num_slice_groups_minus1
        bits.UnsignedExp(0); // num_ref_idx_l0_default_active_minus1
        bits.UnsignedExp(0); // num_ref_idx_l1_default_active_minus1
        bits.Bits(0, 1); // weighted_pred_flag
        bits.Bits(0, 2); // weighted_bipred_idc
        bits.SignedExp(0); // pic_init_qp_minus26
        bits.SignedExp(0); // pic_init_qs_minus26
        bits.SignedExp(0); // chroma_qp_index_offset
        bits.Bits(0, 1); // deblocking_filter_control_present_flag
        bits.Bits(0, 1); // constrained_intra_pred_flag
        bits.Bits(0, 1); // redundant_pic_cnt_present_flag
        return bits.Finish();
    }

    // A start code, the header byte and the payload with emulation prevention (a 0x03 after two zero bytes that a start code
    // could continue).
    private static void AppendNal(List<byte> stream, byte header, byte[] payload)
    {
        stream.AddRange([0, 0, 0, 1, header]);
        var zeros = 0;
        foreach (var value in payload)
        {
            if (zeros >= 2 && value <= 3)
            {
                stream.Add(3);
                zeros = 0;
            }

            stream.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = [];
        private int _used;

        public void Bits(uint value, int count)
        {
            for (var bit = count - 1; bit >= 0; bit--)
            {
                if (_used % 8 == 0)
                {
                    _bytes.Add(0);
                }

                if ((value >> bit & 1) != 0)
                {
                    _bytes[^1] |= (byte)(0x80 >> _used % 8);
                }

                _used++;
            }
        }

        // ue(v)
        public void UnsignedExp(uint value)
        {
            var number = value + 1;
            var length = 32 - System.Numerics.BitOperations.LeadingZeroCount(number);
            Bits(0, length - 1);
            Bits(number, length);
        }

        // se(v)
        public void SignedExp(int value) => UnsignedExp(value > 0 ? (uint)(2 * value - 1) : (uint)(-2 * value));

        public void AlignWithZeros()
        {
            while (_used % 8 != 0)
            {
                Bits(0, 1);
            }
        }

        // rbsp_trailing_bits: a one, then zeros up to the byte's end.
        public byte[] Finish()
        {
            Bits(1, 1);
            AlignWithZeros();
            return [.. _bytes];
        }
    }
}
