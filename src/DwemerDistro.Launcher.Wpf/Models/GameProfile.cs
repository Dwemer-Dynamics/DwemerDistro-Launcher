namespace DwemerDistro.Launcher.Wpf.Models;

/// <param name="IconImageSource">The mod's transparent emblem, as used on the Dwemer Dashboard's
/// mod buttons, shown in the sidebar game list.</param>
/// <param name="BackdropImageSource">A blurred, darkened landscape from the mod's game that fills the
/// hero panel behind the 16:9 artwork instead of flat letterbox bars.</param>
public sealed record GameProfile(
    string Key,
    string Name,
    string GameTitle,
    string Description,
    string HeroImageSource,
    string RailImageSource,
    string IconImageSource,
    string BackdropImageSource)
{
    public static IReadOnlyList<GameProfile> CreateCatalog()
    {
        return new[]
        {
            new GameProfile(
                "CHIM",
                "CHIM (Legacy)",
                "Skyrim Special Edition / Skyrim VR",
                "Meaningful conversations, memories, relationships, and unscripted life across Skyrim.",
                "pack://application:,,,/Assets/GameCenter/chim-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/chim-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/chim-icon.png",
                "pack://application:,,,/Assets/GameCenter/chim-backdrop.jpg"),
            new GameProfile(
                "CHIM4", "CHIM (Beta)", "Skyrim Special Edition",
                "The new CHIM, rebuilt for conversations, memories and life across Skyrim. Requires a new save.",
                "pack://application:,,,/Assets/GameCenter/chim-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/chim-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/chim-icon.png",
                "pack://application:,,,/Assets/GameCenter/chim-backdrop.jpg"),
            new GameProfile(
                "LORKHAN", "LORKHAN (Beta)", "Morrowind / OpenMW",
                "Character conversations, memories, and actions across Morrowind.",
                "pack://application:,,,/Assets/GameCenter/lorkhan-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/lorkhan-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/lorkhan-icon.png",
                "pack://application:,,,/Assets/GameCenter/lorkhan-backdrop.jpg"),
            new GameProfile(
                "DIALECTIC",
                "DIALECTIC",
                "Fallout: New Vegas / TTW",
                "Natural dialogue, durable memories, and character actions across New Vegas and the Capital Wasteland.",
                "pack://application:,,,/Assets/GameCenter/dialectic-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/dialectic-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/dialectic-icon.png",
                "pack://application:,,,/Assets/GameCenter/dialectic-backdrop.jpg"),
            new GameProfile(
                "STOBE",
                "STOBE",
                "Kenshi",
                "Voiced conversations and persistent character memories shaped by your squad and the world.",
                "pack://application:,,,/Assets/GameCenter/stobe-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/stobe-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/stobe-icon.png",
                "pack://application:,,,/Assets/GameCenter/stobe-backdrop.jpg"),
            new GameProfile(
                "REIGN", "REIGN", "Mount & Blade II: Bannerlord",
                "Character conversations, relationships, and persistent memories across Calradia.",
                "pack://application:,,,/Assets/ReignLogo.png",
                "pack://application:,,,/Assets/ReignLogo.png",
                "pack://application:,,,/Assets/GameCenter/reign-icon.png",
                "pack://application:,,,/Assets/GameCenter/reign-backdrop.jpg"),
            // Installed through its own package installer and opened in the browser, not through ddistro_server.
            new GameProfile(
                "ECHOES", "Mirthwood: Echoes", "Mirthwood",
                "Remembered conversations and voiced replies with Mirthwood's residents.",
                "pack://application:,,,/Assets/GameCenter/echoes-hero.jpg",
                "pack://application:,,,/Assets/GameCenter/echoes-rail.jpg",
                "pack://application:,,,/Assets/GameCenter/echoes-icon.png",
                "pack://application:,,,/Assets/GameCenter/echoes-backdrop.jpg")
        };
    }
}
