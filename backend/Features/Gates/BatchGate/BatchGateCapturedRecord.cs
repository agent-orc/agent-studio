using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace AgentStudio.Gates;

/// <summary>A read made for the snapshot that may fall outside the requested history window.</summary>
internal readonly struct BatchGateCapturedRecord<T>
{
    private readonly ExceptionDispatchInfo? _error;
    public T? Value { get; }

    private BatchGateCapturedRecord(T? value, ExceptionDispatchInfo? error)
    {
        Value = value;
        _error = error;
    }

    public T? Get()
    {
        _error?.Throw();
        return Value;
    }

    public static BatchGateCapturedRecord<T> Read(Func<T?> read)
    {
        try { return new(read(), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Preserve the live reader's error when the request actually uses this record.
            return new(default, ExceptionDispatchInfo.Capture(ex));
        }
    }
}
