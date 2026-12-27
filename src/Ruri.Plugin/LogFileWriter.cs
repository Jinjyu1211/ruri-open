using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Ruri;

/// <summary>
/// Writes lines to a file in the background, so that logging never waits for the disk (most lines come from the game
/// thread). At the size limit the file is kept once as ".old" and begun anew. Trouble with the file is tried again
/// later and never reaches the caller.
/// </summary>
internal sealed class LogFileWriter : IDisposable
{
    /// <summary>Lines waiting at most; more than that are dropped rather than kept in memory.</summary>
    private const int Capacity = 4096;

    private static readonly TimeSpan DisposeLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(10);

    private readonly string _path;
    private readonly long _maxBytes;
    private readonly Action<string>? _failed;
    private readonly Channel<string> _lines = Channel.CreateBounded<string>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly Task _loop;
    private StreamWriter? _writer;
    private DateTime _nextTry = DateTime.MinValue;
    private DateTime _nextRotation = DateTime.MinValue;
    private long _size;
    private bool _reported;

    public LogFileWriter(string path, long maxBytes, Action<string>? failed = null)
    {
        _path = path;
        _maxBytes = maxBytes;
        _failed = failed;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>From any thread; returns at once.</summary>
    public void Write(string line) => _lines.Writer.TryWrite(line);

    /// <summary>Writes what is waiting, within a second.</summary>
    public void Dispose()
    {
        _lines.Writer.TryComplete();
        _loop.Wait(DisposeLimit);
    }

    private async Task RunAsync()
    {
        try
        {
            while (await _lines.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_lines.Reader.TryRead(out var line))
                    WriteLine(line);
                Flush();
            }
        }
        finally
        {
            Close();
        }
    }

    private void WriteLine(string line)
    {
        if (DateTime.UtcNow < _nextTry)
            return;
        try
        {
            _writer ??= Open();
            _writer.WriteLine(line);
            _size += Encoding.UTF8.GetByteCount(line) + _writer.NewLine.Length;
            if (_size >= _maxBytes && DateTime.UtcNow >= _nextRotation)
                Rotate();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private StreamWriter Open()
    {
        var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _size = stream.Length;
        return new StreamWriter(stream, new UTF8Encoding(false));
    }

    private void Rotate()
    {
        Close();
        try
        {
            File.Move(_path, _path + ".old", overwrite: true);
        }
        catch (Exception)
        {
            // Somebody reads one of them; the file grows a little more meanwhile.
            _nextRotation = DateTime.UtcNow + RetryAfter;
        }
    }

    private void Flush()
    {
        try
        {
            _writer?.Flush();
        }
        catch (Exception ex)
        {
            Fail(ex);
        }
    }

    private void Close()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception)
        {
            // What was not written is lost; the next line opens the file again.
        }

        _writer = null;
    }

    private void Fail(Exception exception)
    {
        Close();
        _nextTry = DateTime.UtcNow + RetryAfter;
        if (_reported)
            return;
        _reported = true;
        _failed?.Invoke(exception.Message);
    }
}
