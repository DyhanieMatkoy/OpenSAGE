#nullable enable

using OpenSage.Input;
using OpenSage.Logic.Orders;

namespace OpenSage.Logic.OrderGenerators;

/// <summary>
/// Activated by the ATTACK-MOVE command bar button: the next click on the terrain
/// sends the selected units moving towards that position, engaging enemy objects
/// that come within their weapon range.
/// </summary>
public sealed class AttackMoveOrderGenerator(IGame game) : OrderGenerator(game)
{
    public override bool CanDrag => false;

    public override string? GetCursor(KeyModifiers keyModifiers)
    {
        return Cursors.CursorForOrder(OrderType.AttackMove);
    }

    public override OrderGeneratorResult TryActivate(IScene3D scene, KeyModifiers keyModifiers)
    {
        var order = new Order(scene.GetPlayerIndex(scene.LocalPlayer), OrderType.AttackMove);
        order.AddPositionArgument(WorldPosition);
        return OrderGeneratorResult.SuccessAndExit([order]);
    }
}
