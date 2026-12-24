using System.Linq.Expressions;
using Ryoiki;

namespace Boards;

[Id]
public readonly partial record struct ThemeId;

/// <summary>Settings: there is one or there is none, and whoever saves them does not care which.</summary>
[Aggregate]
public closed partial record Theme(ThemeId Id)
{
    public static Decision<Chosen> Choose(ThemeId id, string color) => new Chosen(id, color);

    public sealed partial record Chosen(ThemeId Id, string Color) : Theme(Id)
    {
        public Decision<Chosen> Change(string color) => this with { Color = color };

        public Decision<Fixed> Fix() => new Fixed(Id, Color);
    }

    public sealed partial record Fixed(ThemeId Id, string Color) : Theme(Id);
}

[Specification]
public sealed partial record Colored(string Color)
{
    Expression<Func<Theme.Chosen, bool>> Criteria() => theme => theme.Color == Color;
}

[Feature]
public static partial class SaveTheme
{
    public sealed record Command(ThemeId Id, string Color, long? Version);

    static Decision<Theme.Chosen> Handle(Command command, [Load(Version = nameof(Command.Version))] Theme.Chosen? theme) =>
        theme is null ? Theme.Choose(command.Id, command.Color) : theme.Change(command.Color);
}

/// <summary>The same without looking at the version.</summary>
[Feature]
public static partial class OverwriteTheme
{
    public sealed record Command(ThemeId Id, string Color);

    static async Task<Decision<Theme.Chosen>> Handle(Command command, [Load] Theme.Chosen? theme, Pause pause)
    {
        await pause.Reached();
        return theme is null ? Theme.Choose(command.Id, command.Color) : theme.Change(command.Color);
    }
}

[Feature]
public static partial class Repaint
{
    public sealed record Command(string Color, string Into);

    static Decision<Theme.Chosen> Handle(Command command, [Load<Colored>] Theme.Chosen? theme) =>
        theme is null ? Theme.Choose(ThemeId.New(), command.Into) : theme.Change(command.Into);
}

/// <summary>The caller may leave the version out, but must be right if not.</summary>
[Feature]
public static partial class FixTheme
{
    public sealed record Command(ThemeId Id, long? Version);

    static Decision<Theme.Fixed> Handle(Command command, [Load(Version = "Version")] Theme.Chosen theme) => theme.Fix();
}

/// <summary>The caller must know the version.</summary>
[Feature]
public static partial class FixColor
{
    public sealed record Command(string Color, long Seen);

    static Decision<Theme.Fixed> Handle(Command command, [Load<Colored>(Version = "Seen")] Theme.Chosen theme) => theme.Fix();
}

/// <summary>Lets a test do something in the middle of a feature.</summary>
public sealed class Pause
{
    public Func<Task> Reached { get; set; } = () => Task.CompletedTask;
}
