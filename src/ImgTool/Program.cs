using System.Diagnostics;
using System.Reflection;
using System.Text;
using ImgTool;
using ImgTool.Core;
using ImgTool.Tiff;
using ImgTool.Readers;
using ImgTool.Writers;

return App.Run(args, Console.Out, Console.Error);

namespace ImgTool
{
    public static class App
    {
        public const int ExitOk = 0, ExitUsage = 1, ExitUnsupported = 2, ExitFailed = 3;

        public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }

            Command? cmd = null;
            var sw = Stopwatch.StartNew();
            ImageDocument? doc = null;
            int code;
            string message;
            try
            {
                cmd = CommandLine.Parse(args);
                switch (cmd.Kind)
                {
                    case CommandKind.Help:
                        stdout.WriteLine(CommandLine.Help);
                        return ExitOk;
                    case CommandKind.Version:
                        stdout.WriteLine($"imgtool {Version}");
                        return ExitOk;
                    case CommandKind.Info:
                        doc = ImageReader.Read(cmd.Input!);
                        stdout.Write(InfoCommand.Render(cmd.Input!, doc, cmd.InfoFormat));
                        return ExitOk;
                }

                doc = ImageReader.Read(cmd.Input!);
                // Output is 8 bit unless --depth 16; converting first halves memory and time of the operations.
                int depth = cmd.Settings.Depth ?? 8;
                if (depth == 8) ImageOps.ConvertDepth(doc, 8);
                foreach (var op in cmd.Operations) op.Apply(doc, cmd.Settings);
                ImageOps.ConvertDepth(doc, depth);
                WriteAtomic(doc, cmd.Output!, cmd.Settings);

                code = ExitOk;
                message = $"OK {Path.GetFileName(cmd.Output)} {doc.Width}x{doc.Height} {Describe(doc)} {sw.ElapsedMilliseconds} ms";
                if (!cmd.Quiet)
                {
                    foreach (var w in doc.Warnings) stdout.WriteLine($"WARNING: {w}");
                    stdout.WriteLine(message);
                }
            }
            catch (UsageException ex)
            {
                (code, message) = (ExitUsage, ex.Message);
                stderr.WriteLine($"ERROR: {ex.Message}");
            }
            catch (UnsupportedImageException ex)
            {
                (code, message) = (ExitUnsupported, ex.Message);
                stderr.WriteLine($"ERROR: {ex.Message}");
            }
            catch (Exception ex)
            {
                (code, message) = (ExitFailed, ex.Message);
                stderr.WriteLine($"ERROR: {ex.Message}");
            }

            if (cmd?.LogFile is { } log) WriteLog(log, args, code, message, doc?.Warnings);
            return code;
        }

        private static string Version =>
            typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                .Split('+')[0] ?? "?";

        private static string Describe(ImageDocument doc)
        {
            var sb = new StringBuilder(doc.ColorModel.ToString().ToUpperInvariant());
            int spots = doc.Channels.Count(c => c.Kind == ChannelKind.Spot);
            int alpha = doc.Channels.Count(c => c.Kind == ChannelKind.Alpha);
            int others = doc.Channels.Count - doc.ProcessChannelCount - spots - alpha;
            if (spots > 0) sb.Append($"+{spots} spot");
            if (others > 0) sb.Append($"+{others} extra");
            if (alpha > 0) sb.Append("+alpha");
            sb.Append($" {doc.BitDepth}-bit");
            return sb.ToString();
        }

        /// <summary>Writes to a temp file next to the target and renames it, so Switch never sees partial files.</summary>
        private static void WriteAtomic(ImageDocument doc, string output, Settings settings)
        {
            var full = Path.GetFullPath(output);
            var dir = Path.GetDirectoryName(full)!;
            if (!Directory.Exists(dir)) throw new UsageException($"Output folder does not exist: {dir}");
            var tmp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
            try
            {
                switch (Path.GetExtension(full).ToLowerInvariant())
                {
                    case ".tif" or ".tiff":
                        TiffWriter.Write(doc, tmp, settings.Compression);
                        break;
                    case ".jpg" or ".jpeg":
                        // JPEG has no transparency: put the image on white instead of dropping alpha.
                        ImageOps.Flatten(doc);
                        JpegWriter.Write(doc, tmp, settings.Quality);
                        break;
                    case ".pdf":
                        // The PDF is a flat 8-bit image: transparency goes onto white like for JPEG.
                        ImageOps.Flatten(doc);
                        if (doc.BitDepth == 16) doc.Warn("PDF output is 8 bit.");
                        ImageOps.ConvertDepth(doc, 8);
                        PdfWriter.Write(doc, tmp);
                        break;
                    case ".png":
                        PngWriter.Write(doc, tmp);
                        break;
                    default:
                        throw new UsageException($"Unsupported output extension '{Path.GetExtension(full)}'. Use .tif, .jpg, .png or .pdf.");
                }
                File.Move(tmp, full, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        private static void WriteLog(string path, string[] args, int code, string message, List<string>? warnings)
        {
            try
            {
                var sb = new StringBuilder();
                sb.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} exit={code} {message} | args: {string.Join(' ', args.Select(Quote))}");
                foreach (var w in warnings ?? []) sb.Append($" | warning: {w}");
                File.AppendAllText(path, sb.AppendLine().ToString(), Encoding.UTF8);
            }
            catch (IOException)
            {
                // Logging must never fail the job.
            }

            static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;
        }
    }
}
