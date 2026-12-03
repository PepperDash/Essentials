using System;
using System.Collections.Generic;
using System.Threading;
using Newtonsoft.Json.Linq;
using PepperDash.Core;
using PepperDash.Core.Logging;

namespace PepperDash.Essentials.Iot;

/// <summary>
/// Writes <c>reported</c> of one shadow from <see cref="IotShadow.All"/>. Keeps what it last sent per entry, sends only
/// what changed, coalesces changes that arrive within the window into one update, and refuses an update that would
/// take that shadow's document over the 8 KB shadow limit. There is one writer per shadow in use.
/// </summary>
/// <remarks>
/// Layout: <c>reported.{sectionKey}.{entryKey}</c>, plus <c>reported.schemaVersion</c> on full reports.
/// </remarks>
internal sealed class IotShadowWriter : IDisposable
{
    private readonly IKeyed _logOwner;
    private readonly IIotSink _sink;
    private readonly IotShadow _shadow;
    private readonly TimeSpan _coalesceWindow;
    private readonly object _lock = new object();
    private readonly Timer _flushTimer;

    /// <summary>
    /// <c>reported</c> as this program last sent it.
    /// </summary>
    private readonly JObject _sent = new JObject();

    /// <summary>
    /// The latest entry per (sectionKey, entryKey) not yet sent.
    /// </summary>
    private readonly Dictionary<(string SectionKey, string EntryKey), JObject> _pending =
        new Dictionary<(string, string), JObject>();

    private bool _flushScheduled;

    public IotShadowWriter(IKeyed logOwner, IIotSink sink, IotShadow shadow, TimeSpan coalesceWindow)
    {
        if (!IotShadow.IsKnown(shadow))
            throw new ArgumentException($"shadow '{shadow?.Name}' is not one of the framework's shadows", nameof(shadow));

        _logOwner = logOwner;
        _sink = sink;
        _shadow = shadow;
        _coalesceWindow = coalesceWindow;
        _flushTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// Queues an entry's current state. Sent at the end of the coalesce window as a partial update.
    /// </summary>
    /// <summary>
    /// The shadow this writer writes.
    /// </summary>
    public IotShadow Shadow => _shadow;

    public void Report(string sectionKey, string entryKey, JObject entry)
    {
        lock (_lock)
        {
            _pending[(sectionKey, entryKey)] = entry;

            if (_flushScheduled) return;
            _flushScheduled = true;
            _flushTimer.Change(_coalesceWindow, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Sends every given entry whole, with <c>schemaVersion</c>, now. Used at each connect, when the cloud copy may
    /// differ from what this program last sent. Fields this program sent before and no longer has are deleted.
    /// Anything pending is covered by it and dropped.
    /// </summary>
    public void ReportFull(IEnumerable<(string SectionKey, string EntryKey, JObject Entry)> entries)
    {
        lock (_lock)
        {
            _pending.Clear();

            var reported = new JObject { ["schemaVersion"] = IotLimits.ShadowSchemaVersion };
            foreach (var (sectionKey, entryKey, entry) in entries)
            {
                var section = Section(reported, sectionKey);
                var before = (_sent[sectionKey] as JObject)?[entryKey] as JObject;
                var full = (JObject)entry.DeepClone();
                if (before != null)
                {
                    foreach (var field in before.Properties())
                        if (full[field.Name] == null) full[field.Name] = JValue.CreateNull();
                }
                section[entryKey] = full;
            }

            Send(reported);
        }
    }

    /// <summary>
    /// Sends what is pending. Runs at the end of the coalesce window; internal so tests can run it directly.
    /// </summary>
    internal void Flush()
    {
        lock (_lock)
        {
            _flushScheduled = false;

            // Not connected: keep the changes. The full report at the next connect covers them.
            if (!_sink.IsConnected || _pending.Count == 0) return;

            var reported = new JObject();
            foreach (var pair in _pending)
            {
                var before = (_sent[pair.Key.SectionKey] as JObject)?[pair.Key.EntryKey] as JObject;
                var partial = IotJson.Diff(before, pair.Value);
                if (partial.HasValues) Section(reported, pair.Key.SectionKey)[pair.Key.EntryKey] = partial;
            }
            _pending.Clear();

            if (reported.HasValues) Send(reported);
        }
    }

    /// <summary>
    /// Checks and publishes one update. Must hold the lock.
    /// </summary>
    private void Send(JObject reported)
    {
        if (!_sink.IsConnected)
        {
            _logOwner.LogDebug("IoT not connected; {shadow} update not sent", _shadow.Name);
            return;
        }

        if (!IotLimits.IsValidThingName(_sink.ThingName))
        {
            _logOwner.LogError("IoT thing name '{thingName}' cannot be used in a topic; {shadow} update not sent",
                _sink.ThingName, _shadow.Name);
            return;
        }

        var payload = IotJson.Compact(new JObject { ["state"] = new JObject { ["reported"] = reported } });
        var payloadBytes = IotLimits.Utf8Bytes(payload);

        // What the shadow would hold after this update, as far as this program knows. Portal's desired section
        // also counts toward the limit and is not known here.
        var projected = (JObject)_sent.DeepClone();
        IotJson.Merge(projected, reported);
        var documentBytes = IotLimits.Utf8Bytes(
            IotJson.Compact(new JObject { ["state"] = new JObject { ["reported"] = projected } }));

        var largest = Math.Max(payloadBytes, documentBytes);
        if (largest > IotLimits.MaxShadowDocumentBytes)
        {
            _logOwner.LogError(
                "IoT {shadow} update not sent: the document would be {bytes} bytes, over the {limit}-byte shadow limit",
                _shadow.Name, largest, IotLimits.MaxShadowDocumentBytes);
            return;
        }

        try
        {
            _sink.Publish(IotTopics.Shadow(_sink.ThingName, _shadow, IotShadowTopic.Update), payload, IotLimits.Qos);
        }
        catch (Exception ex)
        {
            _logOwner.LogError(ex, "IoT {shadow} update failed to publish", _shadow.Name);
            return;
        }

        IotJson.Merge(_sent, reported);
    }

    private static JObject Section(JObject reported, string sectionKey)
    {
        if (!(reported[sectionKey] is JObject section))
        {
            section = new JObject();
            reported[sectionKey] = section;
        }
        return section;
    }

    public void Dispose() => _flushTimer.Dispose();
}
