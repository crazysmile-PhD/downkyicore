using System;
using System.Threading;

namespace DownKyi.Services.Download;

internal sealed class AdaptiveRangeQueue
{
    private readonly Lock _gate = new();
    private readonly LinkedList<BuiltinRangeChunk> _chunks = [];
    private readonly bool _canSplit;
    private readonly BuiltinRangeChunk? _opening;
    private readonly AdaptiveSourcePool? _sources;
    private LinkedListNode<BuiltinRangeChunk>? _next;
    private long? _tailSize;

    public AdaptiveRangeQueue(BuiltinRangeChunk[] chunks, bool canSplit, long? openingEnd, AdaptiveSourcePool? sources = null)
    {
        _sources = sources;
        _canSplit = canSplit;
        foreach (var chunk in chunks)
        {
            if (!chunk.IsComplete && chunk.End == openingEnd)
                _opening = chunk;

            if (canSplit && chunk.Position == 0 && _chunks.Last is { Value.Position: 0 } last &&
                last.Value != _opening)
            {
                last.Value = new BuiltinRangeChunk(last.Value.Start, chunk.End, 0);
            }
            else
            {
                _chunks.AddLast(chunk);
            }
        }
        _next = FindPending(_chunks.First);
    }

    public int Active { get; set; }
    public bool HasWork => _next != null;

    public BuiltinRangeChunk Take(long segmentBytes, int workers)
    {
        lock (_gate)
        {
            var node = _next ?? throw new InvalidOperationException("All ranges have already been assigned.");
            var chunk = node.Value;
            var assignment = _sources?.Assign(chunk == _opening, segmentBytes);
            if (assignment != null) segmentBytes = assignment.SegmentBytes;
            if (_canSplit && chunk != _opening)
            {
                var start = chunk.Start + chunk.Position;
                var remaining = chunk.End - start + 1;
                if (remaining <= segmentBytes * workers)
                {
                    _tailSize ??= Math.Max(256 * 1024, (remaining - 1) / workers + 1);
                    segmentBytes = Math.Min(segmentBytes, _tailSize.Value);
                }

                if (remaining > segmentBytes)
                {
                    var end = start + segmentBytes - 1;
                    _chunks.AddAfter(node, new BuiltinRangeChunk(end + 1, chunk.End, 0));
                    node.Value = new BuiltinRangeChunk(chunk.Start, end, chunk.Position);
                }
                else
                {
                    _tailSize = null;
                }
            }

            _next = FindPending(node.Next);
            node.Value.Assignment = assignment;
            return node.Value;
        }
    }

    public BuiltinRangeChunk[] Snapshot()
    {
        lock (_gate)
        {
            // Compact only completed runs. Live writers retain their original chunk objects.
            var node = _chunks.First;
            while (node?.Next is { } following)
            {
                if (node.Value.IsComplete && following.Value.IsComplete &&
                    node.Value.Activity?.IsExpired != false && following.Value.Activity?.IsExpired != false)
                {
                    var start = node.Value.Start;
                    var end = following.Value.End;
                    node.Value = new BuiltinRangeChunk(start, end, end - start + 1);
                    _chunks.Remove(following);
                }
                else
                {
                    node = following;
                }
            }

            return _chunks.ToArray();
        }
    }

    private static LinkedListNode<BuiltinRangeChunk>? FindPending(LinkedListNode<BuiltinRangeChunk>? node)
    {
        while (node?.Value.IsComplete == true) node = node.Next;
        return node;
    }
}
