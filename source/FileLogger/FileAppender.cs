using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;

namespace Karambolo.Extensions.Logging.File;

public readonly struct FileAppenderStreamCreationOptions
{
    public FileAppenderStreamCreationOptions(bool useAsyncIO, bool disableBuffering)
    {
        _useSyncIO = !useAsyncIO;
        DisableBuffering = disableBuffering;
    }

    private readonly bool _useSyncIO;
    public bool UseAsyncIO { get => !_useSyncIO; }

    public bool DisableBuffering { get; }
}

public interface IFileAppender
{
    IFileProvider FileProvider { get; }

    bool EnsureDir(IFileInfo fileInfo);
    Task<bool> EnsureDirAsync(IFileInfo fileInfo, CancellationToken cancellationToken = default);

    Stream CreateAppendStream(IFileInfo fileInfo, FileAppenderStreamCreationOptions options = default);
}

internal class UnrestrictedPhysicalFileProvider : IFileProvider
{
    public static readonly UnrestrictedPhysicalFileProvider Instance = new();

    private UnrestrictedPhysicalFileProvider() { }

    private static char[] GetInvalidFileNameChars() => Path.GetInvalidFileNameChars()
        .Where(c => c != Path.DirectorySeparatorChar && c != Path.AltDirectorySeparatorChar)
        .ToArray();

#if NET8_0_OR_GREATER
    private static readonly SearchValues<char> s_invalidFileNameChars = SearchValues.Create(GetInvalidFileNameChars());
#else
    private static readonly char[] s_invalidFileNameChars = GetInvalidFileNameChars();
#endif

    public IDirectoryContents GetDirectoryContents(string subpath) => throw new NotSupportedException();

    public IFileInfo GetFileInfo(string subpath)
    {
        // Based on: https://github.com/dotnet/runtime/blob/v10.0.15/src/libraries/Microsoft.Extensions.FileProviders.Physical/src/PhysicalFileProvider.cs#L263

        if (string.IsNullOrEmpty(subpath))
        {
            goto InvalidPath;
        }

        ReadOnlySpan<char> pathRoot = Path.GetPathRoot(subpath);
        ReadOnlySpan<char> pathWithoutRoot = subpath.AsSpan(pathRoot.Length);

        if (pathWithoutRoot.IndexOfAny(s_invalidFileNameChars) >= 0)
        {
            goto InvalidPath;
        }

        FileInfo fileInfo;
        // NOTE: The FileInfo constructor normalizes the path internally using Path.GetFullPath.
        try { fileInfo = new FileInfo(subpath); }
        catch { goto InvalidPath; }

        return new PhysicalFileInfo(fileInfo);

    InvalidPath:
        return new NotFoundFileInfo(subpath);
    }

    public IChangeToken Watch(string filter) => throw new NotSupportedException();
}

public class PhysicalFileAppender : IFileAppender, IDisposable
{
    public static readonly PhysicalFileAppender Default = CreateUnrestricted();

    public static PhysicalFileAppender CreateUnrestricted(int appendStreamBufferSize = 4096, FileOptions appendStreamFileOptions = FileOptions.None) =>
        new(UnrestrictedPhysicalFileProvider.Instance, appendStreamBufferSize, appendStreamFileOptions, isOwner: false);

    private readonly IFileProvider _fileProvider;
    private readonly int _appendStreamBufferSize;
    private readonly FileOptions _appendStreamFileOptions;
    private readonly bool _isOwner;

    public PhysicalFileAppender(string root)
        : this(new PhysicalFileProvider(root), isOwner: true) { }

    public PhysicalFileAppender(PhysicalFileProvider fileProvider, bool isOwner = false)
        : this((IFileProvider)fileProvider, 4096, FileOptions.None, isOwner) { }

    public PhysicalFileAppender(PhysicalFileProvider fileProvider, int appendStreamBufferSize, FileOptions appendStreamFileOptions, bool isOwner = false)
        : this((IFileProvider)fileProvider, appendStreamBufferSize, appendStreamFileOptions, isOwner) { }

    private PhysicalFileAppender(IFileProvider fileProvider, int appendStreamBufferSize, FileOptions appendStreamFileOptions, bool isOwner)
    {
        _fileProvider = fileProvider ?? throw new ArgumentNullException(nameof(fileProvider));
        _appendStreamBufferSize = appendStreamBufferSize;
        _appendStreamFileOptions = (appendStreamFileOptions & ~FileOptions.RandomAccess) | FileOptions.SequentialScan | FileOptions.Asynchronous;
        _isOwner = isOwner;
    }

    public void Dispose()
    {
        if (_isOwner)
            FileProvider?.Dispose();
    }

    public PhysicalFileProvider? FileProvider => _fileProvider as PhysicalFileProvider;

    IFileProvider IFileAppender.FileProvider => _fileProvider;

    public bool EnsureDir(IFileInfo fileInfo)
    {
        string? dirPath = Path.GetDirectoryName(fileInfo.PhysicalPath);
        if (Directory.Exists(dirPath))
            return false;

        // NOTE: CreateDirectory(null) throws an ArgumentNullException, which is good enough for our purposes.
        Directory.CreateDirectory(dirPath!);
        return true;
    }

    public Task<bool> EnsureDirAsync(IFileInfo fileInfo, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(EnsureDir(fileInfo));
    }

    public Stream CreateAppendStream(IFileInfo fileInfo, FileAppenderStreamCreationOptions options = default)
    {
        return new FileStream(fileInfo.PhysicalPath!, FileMode.Append, FileAccess.Write, FileShare.Read,
#if NET6_0_OR_GREATER
            !options.DisableBuffering ? _appendStreamBufferSize : 0,
#else
            _appendStreamBufferSize,
#endif
            options.UseAsyncIO ? _appendStreamFileOptions : (_appendStreamFileOptions & ~FileOptions.Asynchronous));
    }
}
