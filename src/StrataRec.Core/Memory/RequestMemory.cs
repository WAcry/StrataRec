using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using StrataRec.Core.Diagnostics;

namespace StrataRec.Core.Memory;

/// <summary>
/// The engine uses <see cref="SharedArrayBufferPool"/>.
/// </summary>
public interface IBufferPool
{
    T[] Rent<T>(int minimumLength);

    void Return<T>(T[] array, bool clearArray);
}

/// <summary><see cref="IBufferPool"/> backed by <see cref="ArrayPool{T}.Shared"/>.</summary>
public sealed class SharedArrayBufferPool : IBufferPool
{
    public static SharedArrayBufferPool Instance { get; } = new();

    public T[] Rent<T>(int minimumLength) => ArrayPool<T>.Shared.Rent(Math.Max(1, minimumLength));

    public void Return<T>(T[] array, bool clearArray) => ArrayPool<T>.Shared.Return(array, clearArray);
}

/// <summary>
/// Told once that a request and every external call it started have ended: its <see cref="RequestMemory"/> has returned
/// its buffers. Until then a call the request abandoned (a timeout) may still be running inside a client, so whatever the
/// request borrowed from its plan (the plan's service clients and connectors) must stay usable.
/// </summary>
public interface IRequestEndObserver
{
    /// <summary>Called on the thread of the last <see cref="RequestMemory.Release"/>, which may be a client's; must not block or throw.</summary>
    void RequestEnded();
}

/// <summary>
/// Operators rent through it and never return what they rent with <see cref="Rent{T}(int)"/>; everything is returned at
/// once when the request and every external I/O it started have finished. A temporary that is over before its method
/// returns is rented with <see cref="RentScratch{T}"/> and given back at once. The arrays of a table's columns that a
/// compaction replaces go back sooner (<see cref="Tables.CandidateTable.Compact"/>).
/// </summary>
/// <remarks>
/// <para>The holder count starts at 1 (the request itself). Each external I/O calls <see cref="Hold"/> when it starts
/// and <see cref="Release"/> when it completes or acknowledges cancellation; the request calls <see cref="Release"/>
/// after it has produced its result. The last release returns all buffers and then tells the
/// <see cref="IRequestEndObserver"/>, if any.</para>
/// <para>A buffer the pool will not take back (an <see cref="IBufferPool"/> throws) is left to the GC, the others are
/// still returned, and the failure goes to the event log as <see cref="RequestEvent.BufferReturnFailed"/>.
/// <see cref="Release"/> never throws for the pool.</para>
/// </remarks>
public sealed class RequestMemory
{
    /// <summary>
    /// Whether <see cref="Release"/> fills returned buffers of unmanaged elements with <see cref="PoisonByte"/>. Set by
    /// the <c>StrataRec.PoisonReturnedBuffers</c> runtime switch.
    /// </summary>
    public static readonly bool PoisonReturnedBuffers =
        AppContext.TryGetSwitch("StrataRec.PoisonReturnedBuffers", out var poison) && poison;

    /// <summary>The byte returned buffers are filled with when <see cref="PoisonReturnedBuffers"/> is on.</summary>
    public const byte PoisonByte = 0xCD;

    private const int InitialLedgerLength = 64;

    private readonly IBufferPool _pool;
    private readonly IRequestEndObserver? _ended;
    private readonly RequestEventLog? _events;
    private readonly string _subject;
    private readonly string? _requestId;
    private readonly object _gate = new();
    private Lease[] _leases = Array.Empty<Lease>(); // guarded by _gate until the last Release
    private int _leaseCount;
    private int _holders = 1;
    private bool _returned;
    private Exception? _refusal; // the first buffer the pool did not take back early, and how many
    private int _refused;

    /// <param name="ended">Told once, after the last <see cref="Release"/> has returned every buffer.</param>
    /// <param name="events">Told of buffers the pool would not take back; null reports nothing.</param>
    /// <param name="subject">The event's subject (the pipeline).</param>
    /// <param name="requestId">The event's sample request.</param>
    public RequestMemory(
        IBufferPool? pool = null, IRequestEndObserver? ended = null, RequestEventLog? events = null, string? subject = null, string? requestId = null)
    {
        _ended = ended;
        _pool = pool ?? SharedArrayBufferPool.Instance;
        _events = events;
        _subject = subject ?? string.Empty;
        _requestId = requestId;
    }

    /// <summary>
    /// Bytes rented with <see cref="Rent{T}(int)"/> so far (approximate, for metrics): what a compaction gave back early
    /// still counts.
    /// </summary>
    public long RentedBytes { get; private set; }

    /// <summary>
    /// Rents an array of at least <paramref name="minimumLength"/> elements. Contents are unspecified. It goes back to
    /// the pool when the request and its calls have ended: a buffer to work in, never the array of a value
    /// (<see cref="Values.ScalarValue"/>'s lists keep their arrays, and values outlive the request).
    /// </summary>
    public T[] Rent<T>(int minimumLength) => Rent<T>(minimumLength, out _);

    /// <summary><see cref="Rent{T}(int)"/>, telling where the buffer is on the ledger, for <see cref="ReturnEarly{T}"/>.</summary>
    internal T[] Rent<T>(int minimumLength, out int lease)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_returned, this);
        }

        var array = _pool.Rent<T>(minimumLength);
        lock (_gate)
        {
            if (_returned)
            {
                _pool.Return(array, RuntimeHelpers.IsReferenceOrContainsReferences<T>());
                throw new ObjectDisposedException(nameof(RequestMemory));
            }

            if (_leaseCount == _leases.Length)
            {
                GrowLedger();
            }

            lease = _leaseCount;
            _leases[_leaseCount++] = new Lease(array, Returner<T>.Instance);
            if (!RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            {
                RentedBytes += (long)array.Length * Unsafe.SizeOf<T>();
            }
        }

        return array;
    }

    /// <summary>Rents an array and zero-fills the first <paramref name="length"/> elements.</summary>
    public T[] RentCleared<T>(int length) => RentCleared<T>(length, out _);

    /// <summary><see cref="RentCleared{T}(int)"/>, telling where the buffer is on the ledger.</summary>
    internal T[] RentCleared<T>(int length, out int lease)
    {
        var array = Rent<T>(length, out lease);
        Array.Clear(array, 0, length);
        return array;
    }

    /// <summary>
    /// Whether no external call of the request is running: only then does <see cref="ReturnEarly{T}"/> give a buffer back.
    /// </summary>
    internal bool NoCallRunning
    {
        get
        {
            lock (_gate)
            {
                return _holders == 1;
            }
        }
    }

    /// <summary>
    /// Gives back, before the request ends, a buffer its owner is done with and nothing of the request reads any more:
    /// now only while no external call of the request is running (a call may have been handed any buffer and uses it
    /// until it really ends) and the buffer is at <paramref name="lease"/>, with the request otherwise. Never throws
    /// for the pool: a buffer it will not take back is reported with those of <see cref="Release"/>.
    /// </summary>
    internal void ReturnEarly<T>(T[] array, int lease)
    {
        lock (_gate)
        {
            if (_holders != 1 || (uint)lease >= (uint)_leaseCount || !ReferenceEquals(_leases[lease].Array, array))
            {
                return;
            }

            _leases[lease] = default;
        }

        try
        {
            Returner<T>.Instance.Return(_pool, array);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                _refusal ??= ex;
                _refused++;
            }
        }
    }

    /// <summary>
    /// Rents a buffer for a computation that is over before the caller returns (a row list, a mask, a selection), given
    /// back with <see cref="ReturnScratch{T}"/> as soon as it is done. It is not on the ledger and not in
    /// <see cref="RentedBytes"/>. Contents are unspecified.
    /// </summary>
    /// <remarks>Only for a buffer nothing else can still reference once it is given back: nothing an operator writes
    /// into the table, hands to a client or keeps across an external call. One never given back is only lost to the
    /// pool.</remarks>
    public T[] RentScratch<T>(int minimumLength) => _pool.Rent<T>(minimumLength);

    /// <summary>Gives back a buffer of <see cref="RentScratch{T}"/>: poisoned when <see cref="PoisonReturnedBuffers"/>
    /// is on.</summary>
    public void ReturnScratch<T>(T[] array) => Returner<T>.Instance.Return(_pool, array);

    /// <summary>Registers an in-flight external operation that may still write into rented buffers.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_returned, this);
            _holders++;
        }
    }

    /// <summary>Releases one holder; the last release returns every rented buffer to the pool.</summary>
    /// <returns>
    /// The holders left. When the request releases its own hold, these are external operations still running after it
    /// returned (metric <c>stratarec.io.abandoned</c>).
    /// </returns>
    public int Release()
    {
        Exception? failure;
        int failed;
        lock (_gate)
        {
            if (_holders <= 0)
            {
                throw new InvalidOperationException("RequestMemory released more times than it was held.");
            }

            _holders--;
            if (_holders > 0)
            {
                return _holders;
            }

            _returned = true;
            RentedBytes = 0;
            failure = _refusal;
            failed = _refused;
        }

        // Once _returned is set no Rent touches the ledger (it checks under the lock and gives a late lease straight back),
        // so the ledger can be walked outside the lock without copying it.
        var leases = _leases;
        var count = _leaseCount;
        _leases = Array.Empty<Lease>();
        _leaseCount = 0;
        for (var i = 0; i < count; i++)
        {
            if (leases[i].Array is not { } array)
            {
                continue; // given back early
            }

            try
            {
                leases[i].Returner.Return(_pool, array);
            }
            catch (Exception ex)
            {
                failure ??= ex;
                failed++;
            }
        }

        if (leases.Length > 0)
        {
            ArrayPool<Lease>.Shared.Return(leases, clearArray: true);
        }

        if (failure is not null)
        {
            _events?.Report(RequestEvent.BufferReturnFailed, _subject, _requestId,
                $"the buffer pool did not take back {failed} of {count} buffer(s), left to the GC: {ExceptionText.Of(failure)}");
        }

        _ended?.RequestEnded(); // also when the pool threw: what the request borrowed must not stay borrowed
        return 0;
    }

    private void GrowLedger()
    {
        var next = ArrayPool<Lease>.Shared.Rent(Math.Max(InitialLedgerLength, _leases.Length * 2));
        _leases.AsSpan(0, _leaseCount).CopyTo(next);
        if (_leases.Length > 0)
        {
            ArrayPool<Lease>.Shared.Return(_leases, clearArray: true);
        }

        _leases = next;
    }

    public bool IsReturned
    {
        get
        {
            lock (_gate)
            {
                return _returned;
            }
        }
    }

    /// <summary>A struct plus a per-type singleton returner, so renting allocates no wrapper object.</summary>
    private readonly record struct Lease(Array? Array, ArrayReturner Returner);

    private abstract class ArrayReturner
    {
        public abstract void Return(IBufferPool pool, Array array);
    }

    private sealed class Returner<T> : ArrayReturner
    {
        public static readonly Returner<T> Instance = new();

        public override void Return(IBufferPool pool, Array array)
        {
            var typed = (T[])array;
            var containsRefs = RuntimeHelpers.IsReferenceOrContainsReferences<T>();
            if (PoisonReturnedBuffers && !containsRefs)
            {
                Poison(typed);
            }

            pool.Return(typed, containsRefs);
        }

        private static void Poison(T[] buffer)
        {
            ref var first = ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(buffer));
            MemoryMarshal.CreateSpan(ref first, buffer.Length * Unsafe.SizeOf<T>()).Fill(PoisonByte);
        }
    }
}
