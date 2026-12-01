using System.Runtime.InteropServices;
using Gst;

namespace StreamerV2;

/// <summary>
/// Resends video packets the server says it never got.
///
/// A packet lost on the way to Broadcast Box is lost for every viewer: the
/// server can only forward what arrived. Without a resend, viewers' decoders
/// stall on the hole (sound keeps playing, the picture freezes) until they
/// give up and ask for a keyframe, about 3 s later in Chrome. Broadcast Box
/// asks for missing packets with RTCP NACKs as soon as it sees the gap, but
/// only if the offer says we take NACKs (do-nack), and webrtcbin's own
/// retransmission needs RTX, which Broadcast Box doesn't negotiate. So this
/// keeps the last few seconds of sent packets and pushes the original packet
/// again, same sequence number, which is what a NACK without RTX asks for.
///
/// Packets are remembered right after the payloader and resent from the
/// streaming thread of the queue in front of the WHIP sink (pads must only be
/// pushed from their own streaming thread), so a resend waits at most one
/// packet interval. SRTP refuses to encrypt a sequence number twice unless
/// told it's a resend of the same payload (allow-repeat-tx).
/// </summary>
internal sealed class NackResponder : IDisposable
{
    // About 5 s of packets at 8 Mbit/s; NACKs come within a fraction of a second.
    private const int Capacity = 4096;
    private const uint RtcpRtpFeedback = 205, NackFeedback = 1;
    private static readonly long MinResendInterval = System.Diagnostics.Stopwatch.Frequency / 10;

    private readonly object _lock = new();
    private readonly nint[] _packets = new nint[Capacity];
    private readonly ushort[] _seqnums = new ushort[Capacity];
    private readonly long[] _resentAt = new long[Capacity];
    private readonly Queue<ushort> _requested = new();
    private uint _ssrc;
    private bool _resending;
    private long _resent;

    // Held in fields: native code keeps calling these.
    private readonly PadProbeCallback _remember;
    private readonly PadProbeCallback _flush;
    private readonly FeedbackCallback _onFeedback;
    private nint _session;
    private ulong _handler;

    public long Resent => Interlocked.Read(ref _resent);
    public bool Listening => _session != 0;

    public NackResponder(Element payloader, Element sendQueue)
    {
        _remember = Remember;
        _flush = Flush;
        _onFeedback = OnFeedback;
        payloader.GetStaticPad("src").AddProbe(PadProbeType.Buffer | PadProbeType.BufferList, _remember);
        sendQueue.GetStaticPad("src").AddProbe(PadProbeType.Buffer | PadProbeType.BufferList, _flush);
    }

    /// <summary>Asks for NACKs in the offer and lets SRTP send a packet twice. Call before the pipeline starts.</summary>
    public static void Prepare(Pipeline pipeline, Element webrtcbin)
    {
        webrtcbin.Connect("on-new-transceiver", (_, args) =>
        {
            if (args.Args.Length > 0 && args.Args[0] is Gst.Object transceiver) transceiver["do-nack"] = true;
        });
        // srtpenc comes inside a bin that is built before it joins the pipeline, so look inside what's added.
        pipeline.DeepElementAdded += (_, args) => AllowRepeats(args.Element);
    }

    private static void AllowRepeats(Element? element)
    {
        if (element?.Factory?.Name == "srtpenc") AllowRepeatsOn(element);
        if (element is not Bin bin) return;
        var iterator = bin.IterateRecurse();
        var value = new GLib.Value();
        while (iterator.Next(ref value) == IteratorResult.Ok)
            if (value.Val is Element child && child.Factory?.Name == "srtpenc") AllowRepeatsOn(child);
    }

    private static void AllowRepeatsOn(Element srtpenc)
    {
        srtpenc["allow-repeat-tx"] = true;
        // libsrtp also refuses anything older than its replay window (128 packets, a fraction of a
        // second of video), and a resend is always behind newer packets.
        srtpenc["replay-window-size"] = (uint)(Capacity * 2);
    }

    /// <summary>Starts listening for NACKs once webrtcbin has made its RTP session (after negotiation starts).</summary>
    public bool TryListen(Pipeline pipeline)
    {
        if (_session != 0) return true;
        var iterator = pipeline.IterateAllByElementFactoryName("rtpbin");
        var value = new GLib.Value();
        if (iterator.Next(ref value) != IteratorResult.Ok || value.Val is not Element rtpbin) return false;
        g_signal_emit_by_name(rtpbin.Handle, "get-internal-session", 0, out var session, 0);
        if (session == 0) return false;
        _handler = g_signal_connect_data(session, "on-feedback-rtcp", Marshal.GetFunctionPointerForDelegate(_onFeedback), 0, 0, 0);
        _session = session;
        return true;
    }

    private PadProbeReturn Remember(Pad pad, PadProbeInfo info)
    {
        if (info.Type.HasFlag(PadProbeType.BufferList) && info.BufferList is { } list)
        {
            var length = gst_buffer_list_length(list.Handle);
            for (uint i = 0; i < length; i++) Store(gst_buffer_list_get(list.Handle, i));
        }
        else if (info.Buffer is { } buffer)
        {
            Store(buffer.Handle);
        }
        return PadProbeReturn.Ok;
    }

    private void Store(nint buffer)
    {
        var header = new byte[12];
        if (buffer == 0 || gst_buffer_extract(buffer, 0, header, 12) != 12) return;
        var seqnum = (ushort)(header[2] << 8 | header[3]);
        var ssrc = (uint)(header[8] << 24 | header[9] << 16 | header[10] << 8 | header[11]);
        gst_mini_object_ref(buffer);
        nint old;
        lock (_lock)
        {
            var slot = seqnum % Capacity;
            old = _packets[slot];
            _packets[slot] = buffer;
            _seqnums[slot] = seqnum;
            _resentAt[slot] = 0;
            _ssrc = ssrc;
        }
        if (old != 0) gst_mini_object_unref(old);
    }

    private void OnFeedback(nint session, uint type, uint fbtype, uint senderSsrc, uint mediaSsrc, nint fci, nint userData)
    {
        if (type != RtcpRtpFeedback || fbtype != NackFeedback || fci == 0) return;
        lock (_lock)
        {
            if (mediaSsrc != _ssrc) return; // audio or another stream
            // FCI: pairs of (first lost seqnum, bitmask of the 16 after it).
            var size = (int)gst_buffer_get_size(fci);
            var data = new byte[size];
            gst_buffer_extract(fci, 0, data, (nuint)size);
            for (var i = 0; i + 4 <= size; i += 4)
            {
                var seqnum = (ushort)(data[i] << 8 | data[i + 1]);
                var mask = data[i + 2] << 8 | data[i + 3];
                _requested.Enqueue(seqnum);
                for (var bit = 0; bit < 16; bit++)
                    if ((mask & 1 << bit) != 0) _requested.Enqueue((ushort)(seqnum + bit + 1));
            }
        }
    }

    private PadProbeReturn Flush(Pad pad, PadProbeInfo info)
    {
        // The resends below go through this same probe.
        if (_resending) return PadProbeReturn.Ok;
        List<nint>? resend = null;
        lock (_lock)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            while (_requested.TryDequeue(out var seqnum))
            {
                var slot = seqnum % Capacity;
                if (_packets[slot] == 0 || _seqnums[slot] != seqnum || now - _resentAt[slot] < MinResendInterval) continue;
                _resentAt[slot] = now;
                resend ??= [];
                resend.Add(gst_mini_object_ref(_packets[slot]));
            }
        }
        if (resend is null) return PadProbeReturn.Ok;

        _resending = true;
        try
        {
            // gst_pad_push takes the extra reference.
            foreach (var packet in resend) gst_pad_push(pad.Handle, packet);
        }
        finally
        {
            _resending = false;
        }
        Interlocked.Add(ref _resent, resend.Count);
        return PadProbeReturn.Ok;
    }

    public void Dispose()
    {
        if (_session != 0)
        {
            g_signal_handler_disconnect(_session, _handler);
            g_object_unref(_session);
            _session = 0;
        }
        lock (_lock)
        {
            for (var i = 0; i < Capacity; i++)
            {
                if (_packets[i] != 0) gst_mini_object_unref(_packets[i]);
                _packets[i] = 0;
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void FeedbackCallback(nint session, uint type, uint fbtype, uint senderSsrc, uint mediaSsrc, nint fci, nint userData);

    [DllImport("gobject-2.0-0.dll", CharSet = CharSet.Ansi)]
    private static extern void g_signal_emit_by_name(nint instance, string signal, uint id, out nint result, nint terminator);

    [DllImport("gobject-2.0-0.dll", CharSet = CharSet.Ansi)]
    private static extern ulong g_signal_connect_data(nint instance, string signal, nint handler, nint data, nint destroy, int flags);

    [DllImport("gobject-2.0-0.dll")]
    private static extern void g_signal_handler_disconnect(nint instance, ulong handler);

    [DllImport("gobject-2.0-0.dll")]
    private static extern void g_object_unref(nint instance);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern nint gst_mini_object_ref(nint obj);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern void gst_mini_object_unref(nint obj);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern nuint gst_buffer_extract(nint buffer, nuint offset, [Out] byte[] dest, nuint size);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern nuint gst_buffer_get_size(nint buffer);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern uint gst_buffer_list_length(nint list);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern nint gst_buffer_list_get(nint list, uint index);

    [DllImport("gstreamer-1.0-0.dll")]
    private static extern int gst_pad_push(nint pad, nint buffer);
}
