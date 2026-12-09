using MMUCS.Core.Imaging.Upscaling;
using Xunit;

namespace MMUCS.Player.Tests;

/// <summary>
/// <see cref="NeuralUpscaler.Onnx"/>: models found as .onnx files with the scale their names give, Install's model, the
/// tiles a fixed-size model is run on, and a whole run through ONNX Runtime with a tiny model written here (nearest-
/// neighbour ×2 on 32×32 tiles), so a picture bigger than a tile comes back exactly as each pixel repeated.
/// </summary>
public class OnnxUpscalerTests
{
    [Theory]
    [InlineData("4xHFA2k_ludvae_realplksr_dysample", 4)]
    [InlineData("2x_AniSD_DC", 2)]
    [InlineData("RealESRGAN_General_x2", 2)]
    [InlineData("model-3x", 3)]
    [InlineData("nomos_uni_span", 4)]
    public void A_model_s_scale_is_the_one_its_name_gives_else_4(string name, int scale) => Assert.Equal(scale, OnnxUpscaler.ScaleOf(name));

    [Fact]
    public void Its_models_are_the_onnx_files_beside_the_one_chosen_and_install_fetches_HFA2k_RealPLKSR()
    {
        var onnx = NeuralUpscaler.Onnx;
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-onnx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string chosen = Path.Combine(dir, "2x_AniSD.onnx");
            File.WriteAllText(chosen, "");
            File.WriteAllText(Path.Combine(dir, "4xNomos.onnx"), "");
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "");
            Assert.Equal(chosen, onnx.Find(chosen));
            Assert.Equal(["2x_AniSD (×2)", "4xNomos (×4)"], onnx.Models(chosen).Select(m => m.ToString()));
            var hfa = onnx.ExtraModels.Single();
            Assert.Equal("4xHFA2k_ludvae_realplksr_dysample", hfa.Name);
            Assert.Equal("https://github.com/Phhofm/models/releases/download/4xHFA2k_ludvae_realplksr_dysample/4xHFA2k_ludvae_realplksr_dysample_256_fp32_fullyoptimized.onnx",
                         onnx.DownloadUrl().ToString());
            Assert.False(onnx.HasModel(chosen, hfa));
            File.WriteAllText(Path.Combine(dir, hfa.Name + ".onnx"), "");
            Assert.True(onnx.HasModel(chosen, hfa));
            Assert.NotEqual(NeuralUpscaler.Esrgan.InstallFolder, onnx.InstallFolder);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_tiles_keep_every_pixel_once_each_starting_an_overlap_before_what_it_keeps()
    {
        const int W = 41, H = 23, Tile = 32, Overlap = 7;
        var kept = new int[W * H];
        foreach (var t in OnnxUpscaler.Tiles(W, H, Tile, Tile, Overlap))
        {
            Assert.Equal((t.KeepX - Overlap, t.KeepY - Overlap), (t.X, t.Y));
            Assert.InRange(t.KeepWidth, 1, Tile - 2 * Overlap);
            for (int y = t.KeepY; y < t.KeepY + t.KeepHeight; y++)
                for (int x = t.KeepX; x < t.KeepX + t.KeepWidth; x++) kept[y * W + x]++;
        }
        Assert.All(kept, n => Assert.Equal(1, n));
    }

    [Fact]
    public void A_picture_bigger_than_the_model_s_tile_comes_back_whole_and_seamless()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mmucs-onnx-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string model = Path.Combine(dir, "2x_nearest.onnx");
            File.WriteAllBytes(model, NearestX2Model(32));
            var onnx = NeuralUpscaler.Onnx;
            Assert.Equal(["2x_nearest (×2)"], onnx.Models(model).Select(m => m.ToString()));

            // 41×23: two tiles across and two down at 32×32 with their overlaps; a see-through corner and a half-clear shadow.
            const int W = 41, H = 23;
            var argb = new uint[W * H];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                    argb[y * W + x] = x < 5 && y < 4 ? 0u : x > 35 ? 0x80000000u : 0xFF000000u | (uint)(x * 6 << 16 | y * 11 << 8 | (x ^ y) * 7 & 0xFF);
            var result = onnx.Upscale(model, [(argb, W, H)], "2x_nearest", 2)[0];

            Assert.Equal(W * H * 4, result.Length);
            for (int y = 0; y < H * 2; y++)
                for (int x = 0; x < W * 2; x++)
                {
                    uint want = argb[y / 2 * W + x / 2], got = result[y * W * 2 + x];
                    Assert.Equal(want >> 24, got >> 24);
                    if (want >> 24 != 0) Assert.Equal(want & 0xFFFFFF, got & 0xFFFFFF);
                }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>
    /// An ONNX model taking a [1, 3, <paramref name="tile"/>, <paramref name="tile"/>] picture and giving it ×2 with each
    /// pixel repeated: a ConvTranspose, stride 2, one 2×2 kernel of ones per channel. Written as protobuf by hand.
    /// </summary>
    private static byte[] NearestX2Model(int tile)
    {
        // TypeProto { tensor_type: { elem_type: FLOAT, shape: { dim: [{ dim_value }…] } } }
        byte[] Shape(params int[] dims) => Proto.Message(1, [.. Proto.Varint(1, 1),
            .. Proto.Message(2, [.. dims.SelectMany(d => Proto.Message(1, Proto.Varint(1, d)))])]);
        byte[] Value(string name, params int[] dims) => [.. Proto.Text(1, name), .. Proto.Message(2, Shape(dims))];
        byte[] Ints(string name, params int[] values) => [.. Proto.Text(1, name), .. values.SelectMany(v => Proto.Varint(8, v)), .. Proto.Varint(20, 7)];

        var weights = new byte[12 * 4];
        for (int i = 0; i < 12; i++) BitConverter.GetBytes(1f).CopyTo(weights, i * 4);
        byte[] node =
        [
            .. Proto.Text(1, "X"), .. Proto.Text(1, "W"), .. Proto.Text(2, "Y"), .. Proto.Text(4, "ConvTranspose"),
            .. Proto.Message(5, Ints("strides", 2, 2)), .. Proto.Message(5, Ints("kernel_shape", 2, 2)),
            .. Proto.Message(5, [.. Proto.Text(1, "group"), .. Proto.Varint(3, 3), .. Proto.Varint(20, 2)]),
        ];
        byte[] initializer = [.. Proto.Varint(1, 3), .. Proto.Varint(1, 1), .. Proto.Varint(1, 2), .. Proto.Varint(1, 2), .. Proto.Varint(2, 1),
                              .. Proto.Text(8, "W"), .. Proto.Bytes(9, weights)];
        byte[] graph =
        [
            .. Proto.Message(1, node), .. Proto.Text(2, "nearest_x2"), .. Proto.Message(5, initializer),
            .. Proto.Message(11, Value("X", 1, 3, tile, tile)), .. Proto.Message(12, Value("Y", 1, 3, tile * 2, tile * 2)),
        ];
        return [.. Proto.Varint(1, 8), .. Proto.Message(7, graph), .. Proto.Message(8, Proto.Varint(2, 13))];
    }

    /// <summary>Just enough protobuf to write an ONNX model.</summary>
    private static class Proto
    {
        private static byte[] Raw(ulong v)
        {
            var bytes = new List<byte>();
            do { byte b = (byte)(v & 0x7F); v >>= 7; bytes.Add(v != 0 ? (byte)(b | 0x80) : b); } while (v != 0);
            return [.. bytes];
        }

        public static byte[] Varint(int field, long value) => [.. Raw((ulong)field << 3), .. Raw((ulong)value)];
        public static byte[] Bytes(int field, byte[] value) => [.. Raw((ulong)field << 3 | 2), .. Raw((ulong)value.Length), .. value];
        public static byte[] Message(int field, byte[] body) => Bytes(field, body);
        public static byte[] Text(int field, string text) => Bytes(field, System.Text.Encoding.UTF8.GetBytes(text));
    }
}
