using System.Globalization;
using ImgTool.Core;
using ImgTool.Tiff;

namespace ImgTool;

public enum CommandKind { Process, Info, Help, Version }

public sealed class Command
{
    public CommandKind Kind { get; set; } = CommandKind.Process;
    public string? Input { get; set; }
    public string? Output { get; set; }
    public string InfoFormat { get; set; } = "text";
    public string? LogFile { get; set; }
    public bool Quiet { get; set; }
    public Settings Settings { get; } = new();
    public List<IOperation> Operations { get; } = [];
}

public static class CommandLine
{
    public static Command Parse(string[] args)
    {
        var cmd = new Command();
        if (args.Length == 0 || args[0] is "-h" or "--help" or "/?" or "help")
        {
            cmd.Kind = CommandKind.Help;
            return cmd;
        }
        if (args[0] is "--version" or "-v")
        {
            cmd.Kind = CommandKind.Version;
            return cmd;
        }

        int i = 0;
        if (args[0] == "info")
        {
            cmd.Kind = CommandKind.Info;
            i = 1;
        }

        var s = cmd.Settings;
        while (i < args.Length)
        {
            string a = args[i++];
            string Next() => i < args.Length ? args[i++] : throw new UsageException($"Option {a} requires a value.");

            switch (a.ToLowerInvariant())
            {
                case "-o" or "--output": cmd.Output = Next(); break;
                case "--format": cmd.InfoFormat = ParseInfoFormat(Next()); break;
                case "--log": cmd.LogFile = Next(); break;
                case "-q" or "--quiet": cmd.Quiet = true; break;

                case "--resize":
                    var (w, h) = Geometry.ParseSize(Next());
                    cmd.Operations.Add(new ResizeOp(w, h));
                    break;
                case "--dpi": cmd.Operations.Add(new DpiOp(ParsePositive(Next(), a), Resample: false)); break;
                case "--resample-dpi": cmd.Operations.Add(new DpiOp(ParsePositive(Next(), a), Resample: true)); break;
                case "--crop":
                    var (cw, ch, cx, cy) = Geometry.ParseRect(Next());
                    cmd.Operations.Add(new CropOp(cw, ch, cx, cy));
                    break;
                case "--extend":
                    var (t, r, b, l) = Geometry.ParseMargins(Next());
                    cmd.Operations.Add(new ExtendOp(t, r, b, l));
                    break;
                case "--rotate": cmd.Operations.Add(new RotateOp(ParseRotation(Next()))); break;
                case "--flatten": cmd.Operations.Add(new FlattenOp()); break;
                case "--flip":
                    cmd.Operations.Add(Next().ToLowerInvariant() switch
                    {
                        "h" or "horizontal" => new FlipOp(true),
                        "v" or "vertical" => new FlipOp(false),
                        var v => throw new UsageException($"Invalid --flip '{v}'. Use h or v.")
                    });
                    break;

                case "--filter": s.Filter = Resampler.ParseFilter(Next()); break;
                case "--fit": s.Mode = ResizeMode.Fit; break;
                case "--fill": s.Mode = ResizeMode.Fill; break;
                case "--exact": s.Mode = ResizeMode.Exact; break;
                case "--compress": s.Compression = TiffWriter.ParseCompression(Next()); break;
                case "--depth":
                    s.Depth = Next() switch
                    {
                        "8" => 8,
                        "16" => 16,
                        var v => throw new UsageException($"Invalid --depth '{v}'. Use 8 or 16.")
                    };
                    break;
                case "--quality":
                    s.Quality = (int)ParsePositive(Next(), a);
                    if (s.Quality > 100) throw new UsageException("--quality must be 1..100.");
                    break;
                case "--extend-fill":
                    s.ExtendFill = Next().Split(',', StringSplitOptions.TrimEntries)
                        .Select(v => ParseNumber(v.TrimEnd('%'), a)).ToArray();
                    break;

                default:
                    if (a.StartsWith('-') && a.Length > 1)
                        throw new UsageException($"Unknown option '{a}'. Run imgtool --help.");
                    if (cmd.Input != null)
                        throw new UsageException($"Unexpected argument '{a}': input is already '{cmd.Input}'.");
                    cmd.Input = a;
                    break;
            }
        }

        if (cmd.Input == null) throw new UsageException("No input file given.");
        if (cmd.Kind == CommandKind.Process && cmd.Output == null)
            throw new UsageException("No output file given (-o <file>).");
        return cmd;
    }

    private static string ParseInfoFormat(string v) => v.ToLowerInvariant() switch
    {
        "text" or "json" or "xml" => v.ToLowerInvariant(),
        _ => throw new UsageException($"Invalid --format '{v}'. Use text, json or xml.")
    };

    private static int ParseRotation(string v)
    {
        int deg = (int)ParseNumber(v, "--rotate");
        deg = ((deg % 360) + 360) % 360;
        if (deg is not (0 or 90 or 180 or 270))
            throw new UsageException($"Invalid --rotate '{v}'. Only multiples of 90 are supported.");
        return deg;
    }

    private static double ParseNumber(string v, string option) =>
        double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d
            : throw new UsageException($"Invalid number '{v}' for {option}.");

    private static double ParsePositive(string v, string option)
    {
        double d = ParseNumber(v, option);
        return d > 0 ? d : throw new UsageException($"{option} must be positive.");
    }

    public const string Help = """
        imgtool - image processing for prepress workflows (TIFF CMYK + spot channels)

        Usage:
          imgtool info <input> [--format text|json|xml]
          imgtool <input> -o <output> [operations...] [settings...]

        Operations (applied in the given order):
          --resize <size>        1200x800, 1200x, x800, 50%, 210mmx297mm (units: px % mm cm in pt)
          --dpi <n>              set resolution only (pixels unchanged)
          --resample-dpi <n>     set resolution keeping physical size (pixels recomputed)
          --crop <WxH+X+Y>       crop rectangle, any units: 100mmx50mm+10mm+10mm
          --extend <margins>     add margins: 3mm | 3mm,5mm | top,right,bottom,left
          --rotate <deg>         90, 180, 270 (clockwise; -90 = 270)
          --flip <h|v>           mirror horizontally / vertically
          --flatten              put the image on white paper and remove transparency

        Photoshop layers are always merged: the composite stored in the TIFF is used and layer
        data is discarded. Without a background layer the transparency is kept (use --flatten).

        Settings (apply to the whole run):
          --fit | --fill | --exact   resize mode when both sides are given (default: fit)
          --filter <name>        lanczos3 (default), mitchell, catmull, bilinear, box, nearest
          --compress <c>         TIFF compression: lzw (default), zip, none
          --depth <8|16>         output bit depth (default: 8; 16 keeps 16-bit data)
          --quality <1-100>      JPEG quality (default 90)
          --extend-fill <v,...>  fill for --extend in % of channel max, one value or one per channel
                                 (default: blank paper - no ink for CMYK, white for RGB)
          --log <file>           append a log line per run
          -q, --quiet            no output on success

        Input: TIFF, PNG (any color type and bit depth, palette, transparency) or JPEG, detected by content.
        Output format is chosen by extension: .tif/.tiff, .jpg/.jpeg, .png, .pdf
        PDF: flattened on white, 8 bit, zip compressed; spot channels stay separate inks (DeviceN).
        Resolution in pixels/cm is converted to dpi (same physical size); output is always in dpi.
        Exit codes: 0 ok, 1 bad arguments, 2 unsupported input, 3 processing error
        """;
}
