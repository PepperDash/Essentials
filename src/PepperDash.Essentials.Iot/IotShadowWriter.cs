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
/// Layout: <c>reported.{sectionKey}.{entryKey}</c>, or <c>reported.{sectionKey}</c> when the entry key is null (the
/// entry is the whole section), plus <c>reported.schemaVersion</c> on full reports.
/// </remarks>
internal sealed class IotShadowWriter : IDisposable
{
    private readonly IKeyed _logOwner;
    private readonly IIotSink _sink;
    private readonly IotShadow _shadow;
    private readonly IotCounters _counters;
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

    /// <summary>
    /// <c>desired</c> as last seen from the cloud (the <c>get</c> reply, then each accepted update), for the size check.
    /// </summary>
    private JObject _desired = new JObject();

    private bool _flushScheduled;

    public IotShadowWriter(IKeyed logOwner, IIotSink sink, IotShadow shadow, TimeSpan coalesceWindow, IotCounters counters = null)
    {
        if (!IotShadow.IsKnown(shadow))
            throw new ArgumentException($"shadow '{shadow?.Name}' is not one of the framework's shadows", nameof(shadow));

        _logOwner = logOwner;
        _sink = sink;
        _shadow = shadow;
        _counters = counters ?? new IotCounters();
        _coalesceWindow = coalesceWindow;
        _flushTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>
    /// The shadow this writer writes.
    /// </summary>
    public IotShadow Shadow => _shadow;

    /// <summary>
    /// Queues an entry's current state. Sent at the end of the coalesce window as a partial update.
    /// </summary>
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
                var before = Sent(sectionKey, entryKey);
                var full = (JObject)entry.DeepClone();
                if (before != null)
                {
                    foreach (var field in before.Properties())
                        if (full[field.Name] == null) full[field.Name] = JValue.CreateNull();
                }
                Put(reported, sectionKey, entryKey, full);
            }

            Send(reported);
        }
    }

    /// <summary>
    /// Deletes, with a null, in one update now: whole entries this program no longer reports, and fields of entries it
    /// still reports that it no longer has (<paramref name="fields"/>: the nulls to send, by entry; a null entry key is
    /// the whole section).
    /// </summary>
    public void Remove(
        IEnumerable<(string SectionKey, string EntryKey)> entries,
        IEnumerable<(string SectionKey, string EntryKey, JObject Nulls)> fields = null)
    {
        lock (_lock)
        {
            var reported = new JObject();
            foreach (var (sectionKey, entryKey) in entries ?? Array.Empty<(string, string)>())
            {
                _pending.Remove((sectionKey, entryKey));
                Section(reported, sectionKey)[entryKey] = JValue.CreateNull();
            }

            foreach (var (sectionKey, entryKey, nulls) in fields ?? Array.Empty<(string, string, JObject)>())
                Put(reported, sectionKey, entryKey, nulls.DeepClone());

            if (reported.HasValues) Send(reported);
        }
    }

    /// <summary>
    /// Deletes whole sections from <c>reported</c> with a null, now. Used for the sections of features the processor
    /// has switched off.
    /// </summary>
    public void RemoveSections(IEnumerable<string> sectionKeys)
    {
        lock (_lock)
        {
            var reported = new JObject();
            foreach (var sectionKey in sectionKeys)
            {
                foreach (var key in new List<(string SectionKey, string EntryKey)>(_pending.Keys))
                    if (key.SectionKey == sectionKey) _pending.Remove(key);
                reported[sectionKey] = JValue.CreateNull();
            }

            if (reported.HasValues) Send(reported);
        }
    }

    /// <summary>
    /// Replaces the known <c>desired</c> with the whole section from a <c>get</c> reply (null when there is none).
    /// </summary>
    public void SetDesired(JObject desired)
    {
        lock (_lock) _desired = desired == null ? new JObject() : (JObject)desired.DeepClone();
    }

    /// <summary>
    /// Applies an accepted update's <c>desired</c> to the known <c>desired</c>.
    /// </summary>
    public void MergeDesired(JObject update)
    {
        if (update == null) return;
        lock (_lock) IotJson.Merge(_desired, update);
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
                var before = Sent(pair.Key.SectionKey, pair.Key.EntryKey);
                var partial = IotJson.Diff(before, pair.Value);
                if (partial.HasValues) Put(reported, pair.Key.SectionKey, pair.Key.EntryKey, partial);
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

        // What the shadow would hold after this update, as far as this program knows: what it has reported, plus
        // desired as last seen from the cloud. Metadata does not count toward the limit.
        var projected = (JObject)_sent.DeepClone();
        IotJson.Merge(projected, reported);
        var state = new JObject { ["reported"] = projected };
        if (_desired.HasValues) state["desired"] = _desired;
        var documentBytes = IotLimits.Utf8Bytes(IotJson.Compact(new JObject { ["state"] = state }));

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
        _counters.ShadowUpdateSent();
    }

    /// <summary>
    /// The entry as this program last sent it; the whole section when <paramref name="entryKey"/> is null. Must hold
    /// the lock.
    /// </summary>
    private JObject Sent(string sectionKey, string entryKey)
    {
        var section = _sent[sectionKey] as JObject;
        return entryKey == null ? section : section?[entryKey] as JObject;
    }

    /// <summary>
    /// Puts an entry's value in an update: under its section, or as the section when <paramref name="entryKey"/> is
    /// null.
    /// </summary>
    private static void Put(JObject reported, string sectionKey, string entryKey, JToken value)
    {
        if (entryKey == null) reported[sectionKey] = value;
        else Section(reported, sectionKey)[entryKey] = value;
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
