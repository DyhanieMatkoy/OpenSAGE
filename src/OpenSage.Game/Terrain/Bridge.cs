using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenSage.Data.Map;
using OpenSage.Graphics;
using OpenSage.Graphics.Cameras;
using OpenSage.Graphics.Rendering;
using OpenSage.Logic.Object;
using OpenSage.Mathematics;

namespace OpenSage.Terrain;

public sealed class Bridge : DisposableBase
{
    private readonly GameObject _bridgeObject;
    private readonly Model _model;
    private readonly ModelInstance _modelInstance;
    private readonly List<Tuple<ModelSubObject, Matrix4x4>> _meshes;

    // Deck surface approximation for gameplay queries (the height map under
    // a bridge is the water/riverbed, not the road).
    private Vector3 _deckStart;
    private Vector3 _deckEnd;
    private float _deckHalfWidth;
    private float _deckAxisLengthSquared = 1f;

    /// <summary>
    /// Height of the road surface at the given horizontal position, if that
    /// position lies on this bridge's deck. The deck is modeled as a ruled
    /// surface between the two bank heights (the model origin sits at road
    /// level; rails rise above it), spanning the deck's width.
    /// </summary>
    public bool TryGetDeckHeight(float x, float y, out float height)
    {
        height = 0f;

        if (_model == null)
        {
            return false;
        }

        var dx = _deckEnd.X - _deckStart.X;
        var dy = _deckEnd.Y - _deckStart.Y;
        var t = ((x - _deckStart.X) * dx + (y - _deckStart.Y) * dy) / _deckAxisLengthSquared;
        if (t < -0.02f || t > 1.02f)
        {
            return false;
        }

        t = Math.Clamp(t, 0f, 1f);
        var px = x - (_deckStart.X + dx * t);
        var py = y - (_deckStart.Y + dy * t);
        if (MathF.Sqrt(px * px + py * py) > _deckHalfWidth)
        {
            return false;
        }

        height = _deckStart.Z + (_deckEnd.Z - _deckStart.Z) * t;
        return true;
    }

    internal Bridge(
        IGameEngine gameEngine,
        MapObject mapObject,
        in Vector3 startPosition,
        in Vector3 endPosition)
    {
        var template = gameEngine.AssetLoadContext.AssetStore.BridgeTemplates.GetByName(mapObject.TypeName);
        if (template == null)
        {
            return;
        }

        var model = template.BridgeModelName.Value;
        if (model == null)
        {
            return;
        }

        // TODO: Cache this.
        var genericBridgeDefinition = gameEngine.AssetLoadContext.AssetStore.ObjectDefinitions.GetByName("GenericBridge");

        _bridgeObject = gameEngine.GameLogic.CreateObject(genericBridgeDefinition, null);
        _bridgeObject.SetMapObjectProperties(mapObject);

        _model = model;

        _modelInstance = AddDisposable(_model.CreateInstance(gameEngine.AssetLoadContext));

        _modelInstance.Update(TimeInterval.Zero);

        _meshes = CreateMeshes(
            gameEngine,
            template,
            startPosition,
            endPosition,
            _model,
            _modelInstance);
    }

    private List<Tuple<ModelSubObject, Matrix4x4>> CreateMeshes(
        IGameEngine gameEngine,
        BridgeTemplate template,
        in Vector3 startPosition,
        in Vector3 endPosition,
        Model model,
        ModelInstance modelInstance)
    {
        const float heightBias = 1f;

        var bridgeLeft = model.SubObjects.First(x => x.Name.Contains("BRIDGE_LEFT"));
        var bridgeSpan = model.SubObjects.First(x => x.Name.Contains("BRIDGE_SPAN"));
        var bridgeRight = model.SubObjects.First(x => x.Name.Contains("BRIDGE_RIGHT"));

        float GetLength(ModelSubObject subObject)
        {
            var transformedBounds = AxisAlignedBoundingBox.Transform(subObject.RenderObject.BoundingBox, modelInstance.RelativeBoneTransforms[subObject.Bone.Index]);
            return transformedBounds.Max.X - transformedBounds.Min.X;
        }

        // See how many spans we can fit in.
        var lengthLeft = GetLength(bridgeLeft) * template.BridgeScale;
        var lengthSpan = GetLength(bridgeSpan) * template.BridgeScale;
        var lengthRight = GetLength(bridgeRight) * template.BridgeScale;

        var startPositionWithHeight = startPosition;
        startPositionWithHeight.Z = gameEngine.Scene3D.Terrain.HeightMap.GetHeight(startPosition.X, startPosition.Y) + heightBias;

        var endPositionWithHeight = endPosition;
        endPositionWithHeight.Z = gameEngine.Scene3D.Terrain.HeightMap.GetHeight(endPosition.X, endPosition.Y) + heightBias;

        // Deck footprint for TryGetDeckHeight: the road runs between the two
        // bank points, as wide as the bridge model (Y extent, like the towers
        // are placed from the left piece's bounds).
        var transformedLeftBoundsForWidth = AxisAlignedBoundingBox.Transform(
            bridgeLeft.RenderObject.BoundingBox,
            modelInstance.RelativeBoneTransforms[bridgeLeft.Bone.Index]);
        _deckStart = startPositionWithHeight;
        _deckEnd = endPositionWithHeight;
        _deckHalfWidth = (transformedLeftBoundsForWidth.Max.Y - transformedLeftBoundsForWidth.Min.Y) * template.BridgeScale * 0.5f;
        _deckAxisLengthSquared = MathF.Max(1f, Vector3.DistanceSquared(
            new Vector3(startPosition.X, startPosition.Y, 0f),
            new Vector3(endPosition.X, endPosition.Y, 0f)));

        var horizontalDistance = Vector3.Distance(startPosition, endPosition);

        var distance = Vector3.Distance(startPositionWithHeight, endPositionWithHeight);

        var spanLength = distance - lengthLeft - lengthRight;

        // There are zero or more spans in the bridge, as space permits.
        var numSpans = (int)(spanLength / lengthSpan);

        var totalLength = lengthLeft + (lengthSpan * numSpans) + lengthRight;
        var scaleX = distance / totalLength;

        var rotationAroundZ = QuaternionUtility.CreateRotation(Vector3.UnitX, Vector3.Normalize(endPosition - startPosition));

        var rotationAroundY = Matrix4x4.CreateRotationY(-MathF.Atan((endPositionWithHeight.Z - startPositionWithHeight.Z) / horizontalDistance));

        var worldMatrix =
            Matrix4x4.CreateScale(scaleX, 1, 1) *
            Matrix4x4.CreateScale(template.BridgeScale) *
            rotationAroundY *
            Matrix4x4.CreateFromQuaternion(rotationAroundZ) *
            Matrix4x4.CreateTranslation(startPositionWithHeight);

        var meshes = new List<Tuple<ModelSubObject, Matrix4x4>>();

        var currentOffset = 0f;
        Matrix4x4 GetLocalTranslation(ModelSubObject subObject)
        {
            var transformedBounds = AxisAlignedBoundingBox.Transform(subObject.RenderObject.BoundingBox, modelInstance.RelativeBoneTransforms[subObject.Bone.Index]);
            var w3dOffset = transformedBounds.Min.X;

            var result =
                modelInstance.RelativeBoneTransforms[subObject.Bone.Index] *
                Matrix4x4.CreateTranslation(new Vector3(currentOffset, 0, 0)) *
                Matrix4x4.CreateTranslation(new Vector3(-w3dOffset, 0, 0)) *
                worldMatrix;

            currentOffset += (transformedBounds.Max.X - transformedBounds.Min.X);

            return result;
        }

        meshes.Add(Tuple.Create(bridgeLeft, GetLocalTranslation(bridgeLeft)));

        for (var i = 0; i < numSpans; i++)
        {
            meshes.Add(Tuple.Create(bridgeSpan, GetLocalTranslation(bridgeSpan)));
        }

        meshes.Add(Tuple.Create(bridgeRight, GetLocalTranslation(bridgeRight)));

        var transformedLeftBounds = AxisAlignedBoundingBox.Transform(bridgeLeft.RenderObject.BoundingBox, modelInstance.RelativeBoneTransforms[bridgeLeft.Bone.Index]);

        new BridgeTowers(
            template,
            _bridgeObject.Owner,
            gameEngine,
            worldMatrix,
            0,
            transformedLeftBounds.Min.Y,
            totalLength / template.BridgeScale,
            transformedLeftBounds.Max.Y,
            rotationAroundZ);

        return meshes;
    }

    internal void BuildRenderList(RenderList renderList, Camera camera)
    {
        if (_model == null)
        {
            return;
        }

        foreach (var meshMatrix in _meshes)
        {
            // TODO: Don't do this.
            var index = Array.IndexOf(_model.SubObjects, meshMatrix.Item1);

            meshMatrix.Item1.RenderObject.BuildRenderListWithWorldMatrix(
                renderList,
                camera,
                _modelInstance,
                _modelInstance.MeshInstances[index],
                meshMatrix.Item1.Bone,
                meshMatrix.Item2,
                true);
        }
    }
}
