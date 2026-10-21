namespace ImgTool.Core;

/// <summary>Invalid command line or operation parameters (exit code 1).</summary>
public class UsageException(string message) : Exception(message);

/// <summary>Input file is not readable or uses an unsupported layout (exit code 2).</summary>
public class UnsupportedImageException(string message) : Exception(message);
