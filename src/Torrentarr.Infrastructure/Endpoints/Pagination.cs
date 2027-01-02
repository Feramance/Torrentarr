namespace Torrentarr.Infrastructure.Endpoints;

public static class Pagination
{
    public static int Offset(int page, int pageSize, bool oneBased = false) =>
        (int)Math.Min(Math.Max(0, (long)page - (oneBased ? 1 : 0)) * Math.Max(0, pageSize), int.MaxValue);
}
