using System.Text.Json;

static class FloatingWindowLayout
{
    public static Point Corner(Rectangle area, Size size) =>
        Fit(new Rectangle(area.Right - size.Width - 20, area.Bottom - size.Height - 24, size.Width, size.Height), [area], area);

    public static Point Fit(Rectangle window, IEnumerable<Rectangle> workingAreas, Rectangle primary)
    {
        var bestOverlap = 0L;
        var target = primary;
        foreach (var area in workingAreas)
        {
            var overlap = Rectangle.Intersect(window, area);
            var pixels = (long)overlap.Width * overlap.Height;
            if (pixels <= bestOverlap) continue;
            target = area;
            bestOverlap = pixels;
        }
        if (bestOverlap == 0)
            window.Location = new Point(primary.Right - window.Width - 20, primary.Bottom - window.Height - 24);
        return new Point(
            Math.Clamp(window.X, target.Left, Math.Max(target.Left, target.Right - window.Width)),
            Math.Clamp(window.Y, target.Top, Math.Max(target.Top, target.Bottom - window.Height)));
    }

    public static Point? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var file = File.OpenRead(path);
            if (file.Length > 2048) return null;
            var saved = JsonSerializer.Deserialize<SavedLocation>(file);
            return saved is { X: >= -131072 and <= 131072, Y: >= -131072 and <= 131072 } ? new(saved.X, saved.Y) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static void Save(string path, Point position)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new SavedLocation(position.X, position.Y)));
            File.Move(temporary, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    sealed record SavedLocation(int X, int Y);
}
