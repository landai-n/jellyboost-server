using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;

namespace Jellyboost.Abstractions;

/// <summary>Wraps a file result so the file counts as being read for exactly as long as the response is written.</summary>
public sealed class ArchiveReaderResult : ActionResult
{
    private readonly ActionResult _inner;
    private readonly string _path;
    private readonly ArchiveReaderKind _kind;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArchiveReaderResult"/> class.
    /// </summary>
    /// <param name="inner">The result to run.</param>
    /// <param name="path">The file it reads.</param>
    /// <param name="kind">The kind of reader.</param>
    public ArchiveReaderResult(ActionResult inner, string path, ArchiveReaderKind kind)
    {
        _inner = inner;
        _path = path;
        _kind = kind;
    }

    /// <inheritdoc />
    public override async Task ExecuteResultAsync(ActionContext context)
    {
        using var scope = ArchiveGate.Readers.Acquire(_path, _kind);
        await _inner.ExecuteResultAsync(context).ConfigureAwait(false);
    }
}
