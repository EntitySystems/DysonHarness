namespace DysonHarness;

/// <summary>
/// Display window over a session's A2UI surfaces: only the newest <see cref="DysonA2uiProtocol.MaxRenderedSurfaces"/>
/// live surfaces render. Pure and derived from the turn list, so a live session and a reloaded one agree and
/// nothing is cached. Order is the position of the hosting turn (creation order, not revision time), so an update
/// never moves a surface. Older surfaces stay stored on their turns and the turn's chat text stays; only the
/// surface is not drawn. Stubs (error strip, no components) are not live surfaces: they do not count.
/// A surface bound to a question lives on the question's turn, so it orders by that turn, not by when the form was created.
/// </summary>
public static class DysonA2uiSurfaceWindow
{
    /// <summary>True for a DisplayInfo turn holding a surface with components. The HUD turn never counts: it takes no slot and never ages out.</summary>
    public static bool HasLiveSurface(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        return turn.Kind == DysonAgentTurnKind.DisplayInfo && turn.A2uiSurface is { Components.Count: > 0 } && !DysonMetaHud.IsHudTurn(turn);
    }

    /// <summary>
    /// Index of the oldest turn whose live surface renders; 0 when at most <paramref name="max"/> exist.
    /// A turn at an index below this has its surface hidden. Walks backward and stops at the cutoff.
    /// </summary>
    public static int FirstRenderedIndex(
        IReadOnlyList<DysonAgentTurn> turns,
        int max = DysonA2uiProtocol.MaxRenderedSurfaces)
    {
        ArgumentNullException.ThrowIfNull(turns);

        var seen = 0;
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            if (HasLiveSurface(turns[i]) && ++seen == max)
                return i;
        }

        return 0;
    }
}
