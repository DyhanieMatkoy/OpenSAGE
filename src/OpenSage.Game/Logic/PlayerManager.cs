using System;
using System.Collections.Generic;
using System.Linq;
using OpenSage.Content;
using OpenSage.Utilities.Extensions;

namespace OpenSage.Logic;

public sealed class PlayerManager : IPersistableObject
{
    private readonly IGame _game;

    public IReadOnlyList<Player> Players => _players;
    private Player[] _players;

    public Player LocalPlayer { get; private set; }

    internal PlayerManager(IGame game)
    {
        _game = game;
        _players = Array.Empty<Player>();
    }

    internal void OnNewGame(Data.Map.Player[] mapPlayers, GameType gameType)
    {
        _players = CreatePlayers(mapPlayers, gameType).ToArray();

        LocalPlayer = null;

        foreach (var player in _players)
        {
            if (player.IsHuman)
            {
                LocalPlayer = player;
                break;
            }
        }

        if (LocalPlayer == null && _players.Length > 2)
        {
            // TODO: Probably not the right way to do it.
            LocalPlayer = _players[2];
        }

        // TODO: Setup player relationships.
    }

    // This needs to operate on the entire player list, because players have references to each other
    // (allies and enemies).
    private IEnumerable<Player> CreatePlayers(Data.Map.Player[] mapPlayers, GameType gameType)
    {
        var players = new Dictionary<string, Player>();
        var allies = new Dictionary<string, string[]>();
        var enemies = new Dictionary<string, string[]>();

        var id = 0u;
        foreach (var mapPlayer in mapPlayers)
        {
            var player = Player.FromMapData(id++, mapPlayer, _game, gameType != GameType.SinglePlayer);
            players[player.Name] = player;
            allies[player.Name] =
                mapPlayer.Allies?.Split(' ')
                .Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? []; // Neutral has a player name of "", so it's important not to add empty strings
            enemies[player.Name] =
                mapPlayer.Enemies?.Split(' ')
                .Where(s => !string.IsNullOrEmpty(s)).ToArray() ?? []; // Neutral has a player name of "", so it's important not to add empty strings
        }

        foreach (var (name, player) in players)
        {
            // Map template players (e.g. neutral/civilian) can reference players by
            // names that don't exist in the actual game (e.g. "SkirmishAmerica"),
            // so skip unknown names instead of throwing.
            player.Allies = ResolvePlayers(name, allies[name], players, "ally");
            player.Enemies = ResolvePlayers(name, enemies[name], players, "enemy");
        }

        return players.Values;
    }

    private static HashSet<Player> ResolvePlayers(
        string playerName,
        string[] referencedNames,
        Dictionary<string, Player> players,
        string relationship)
    {
        var result = new HashSet<Player>();
        foreach (var referencedName in referencedNames)
        {
            if (players.TryGetValue(referencedName, out var referenced))
            {
                result.Add(referenced);
            }
            else
            {
                Console.WriteLine($"[OpenSage] Player '{playerName}' references unknown {relationship} '{referencedName}'; ignoring.");
            }
        }
        return result;
    }

    public Player GetPlayerByName(string name)
    {
        return Array.Find(_players, x => x.Name == name);
    }

    public Player GetPlayerByIndex(uint index)
    {
        return _players[(int)index];
    }

    public int GetPlayerIndex(Player player)
    {
        return Array.IndexOf(_players, player);
    }

    // TODO: Is this right?
    public Player GetCivilianPlayer() => _players[1];

    /// <summary>
    /// Returns the "neutral" player. There is always a player that is "neutral"
    /// with respect to all other players. This is so that everything can be
    /// associated with a non-null player, to simplify the universe.
    /// </summary>
    public Player NeutralPlayer => _players[0];

    internal void LogicTick()
    {
        foreach (var player in _players)
        {
            player.LogicTick();
        }
    }

    public void Persist(StatePersister reader)
    {
        reader.PersistVersion(1);

        reader.PersistArrayWithUInt32Length(
            _players,
            static (StatePersister persister, ref Player item) =>
            {
                persister.PersistObjectValue(item);
            });
    }
}
