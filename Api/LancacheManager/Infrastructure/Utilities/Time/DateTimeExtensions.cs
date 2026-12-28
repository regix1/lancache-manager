// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using LancacheManager.Core.Interfaces;

namespace LancacheManager.Infrastructure.Utilities;

/// <summary>
/// Extension methods for DateTime to simplify UTC timezone handling. Npgsql already hands back
/// timestamptz columns with Kind set to Utc, so these are for the values that do not come from a
/// query: anything deserialized, constructed in memory, or read out of a settings file arrives
/// with Kind unset, and comparing that against a UTC value silently shifts it.
/// </summary>
public static class DateTimeExtensions
{
    // ===== UTC Marking Methods =====

    /// <summary>
    /// Marks a DateTime as UTC. Use on a value whose Kind is unset but which is known to already
    /// hold a UTC instant; this labels it rather than converting it.
    /// </summary>
    public static DateTime AsUtc(this DateTime dt)
        => DateTime.SpecifyKind(dt, DateTimeKind.Utc);

    /// <summary>
    /// The UTC instant a date from a request names. One sent with a zone offset arrives as local time and is
    /// converted; one sent with no zone is read as UTC.
    /// </summary>
    public static DateTime ToUtc(this DateTime dt)
        => dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt.AsUtc();

    // ===== Unix Timestamp Conversion Methods =====

    /// <summary>
    /// Converts Unix timestamp (seconds since epoch) to UTC DateTime.
    /// </summary>
    public static DateTime FromUnixSeconds(this long unixSeconds)
        => DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;

    /// <summary>
    /// Marks a nullable DateTime as UTC. Returns null if input is null.
    /// </summary>
    public static DateTime? AsUtc(this DateTime? dt)
        => dt.HasValue ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc) : null;

    /// <summary>
    /// Marks all DateTime properties as UTC for a single entity that implements IUtcMarkable.
    /// Returns the same entity for fluent chaining.
    /// </summary>
    public static T WithUtcMarking<T>(this T entity) where T : IUtcMarkable
    {
        entity.MarkDateTimesAsUtc();
        return entity;
    }

    /// <summary>
    /// Marks all DateTime properties as UTC for a collection of entities.
    /// Returns the same list for fluent chaining.
    /// </summary>
    public static List<T> WithUtcMarking<T>(this List<T> entities) where T : IUtcMarkable
    {
        foreach (var entity in entities)
        {
            entity.MarkDateTimesAsUtc();
        }
        return entities;
    }

    /// <summary>
    /// The current instant at the resolution the timestamp column keeps. PostgreSQL stores a
    /// timestamp to the microsecond, while <see cref="DateTime.UtcNow"/> carries ticks ten
    /// times finer, so a stamp taken straight from the clock is handed back to the caller in a form
    /// the database will never return. The version precondition compares exact instants, so a
    /// caller sending that stamp back would be turned down against the very write that produced it.
    /// </summary>
    public static DateTime StoredNow()
    {
        long ticks = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMicrosecond * TimeSpan.TicksPerMicrosecond;
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>
    /// Whether the stored row still carries the stamp the caller read it at.
    /// </summary>
    public static bool IsUnchangedSince(this DateTime storedAtUtc, DateTime expectedUpdatedAt)
    {
        // A stamp sent back with a zone offset rather than the Z it was handed out with still names
        // the same instant, so it is compared as one.
        return storedAtUtc.Ticks == expectedUpdatedAt.ToUtc().Ticks;
    }

    /// <summary>
    /// Marks all DateTime properties as UTC for an IEnumerable of entities.
    /// Materializes to a List and returns it.
    /// </summary>
    public static List<T> WithUtcMarking<T>(this IEnumerable<T> entities) where T : IUtcMarkable
    {
        var list = entities.ToList();
        foreach (var entity in list)
        {
            entity.MarkDateTimesAsUtc();
        }
        return list;
    }
}
