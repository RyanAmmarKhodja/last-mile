using LastMile.Profile.DTOs;
using LastMile.Profile.Enums;

namespace LastMile.Profile.Services;

/// <summary>Paging and search helpers shared by the profile services.</summary>
internal static class ProfileQueries
{
    public const int MaxPageSize = 100;

    /// <summary>Highest page accepted, so that (page - 1) * pageSize always fits in an int (no negative OFFSET).</summary>
    public const int MaxPage = int.MaxValue / MaxPageSize;

    /// <summary>
    /// Escape character used by <see cref="SearchPattern"/>. Pass it to EF.Functions.ILike: without it, Npgsql emits
    /// ESCAPE '' and the backslashes are matched literally, so a search containing % or _ finds nothing.
    /// </summary>
    public const string LikeEscape = @"\";

    public static (int Page, int PageSize) Normalize(int page, int pageSize) =>
        (Math.Clamp(page, 1, MaxPage), Math.Clamp(pageSize, 1, MaxPageSize));

    /// <summary>ILIKE pattern for a free-text term, with LIKE wildcards in the term escaped.</summary>
    public static string? SearchPattern(string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return null;
        var escaped = search.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
        return $"%{escaped}%";
    }

    public static string StatusOrDefault(ProfileStatus? status) => (status ?? ProfileStatus.ACTIVE).ToString();

    public static PagedResultDto<T> Page<T>(IReadOnlyList<T> items, int page, int pageSize, int total) =>
        new(items, page, pageSize, total);
}
