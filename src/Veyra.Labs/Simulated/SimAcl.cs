namespace Veyra.Labs.Simulated;

/// <summary>
/// A POSIX access control list, as setfacl keeps it. On a file's own list the mask is the group bits of its mode, as on
/// Linux, so <see cref="Group"/> holds what the owning group was given and <see cref="User"/>, <see cref="Other"/> and
/// <see cref="Mask"/> are not used. A folder's default list, which new files in it start with, uses all of them.
/// </summary>
public sealed record SimAcl
{
    public int User { get; set; }
    public int Group { get; set; }
    public int Other { get; set; }
    public int? Mask { get; set; }
    public Dictionary<string, int> Users { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Groups { get; init; } = new(StringComparer.Ordinal);

    public SimAcl Copy() => this with { Users = new(Users, StringComparer.Ordinal), Groups = new(Groups, StringComparer.Ordinal) };

    /// <summary>The most any named entry and the owning group are given, which is what setfacl makes the mask.</summary>
    internal int Union() => Users.Values.Concat(Groups.Values).Aggregate(Group, (all, bits) => all | bits);
}
