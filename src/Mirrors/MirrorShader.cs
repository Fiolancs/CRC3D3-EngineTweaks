using System.Collections.Generic;
using System.IO;
using System.Linq;
using CRC3D3_EngineTweaks.Common;
using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D3_EngineTweaks.Mirrors;

/// <summary>The passes of Mirror.shader, in its order.</summary>
internal enum MirrorStep
{
    DepthPrepass,
    Count,
    Enter,
    Clear,
    Restore
}

/// <summary>Draws the meshes of mirrors with unity/Assets/Mirror.shader.</summary>
internal static class MirrorShader
{
    private const string FileName = "stencil_mirrors";

    private static readonly int parentStencilRef = Shader.PropertyToID("_MirrorParentStencilRef");
    private static readonly int parentStencilComp = Shader.PropertyToID("_MirrorParentStencilComp");
    private static readonly int enterStencilOp = Shader.PropertyToID("_MirrorEnterStencilOp");
    private static readonly int stencilRef = Shader.PropertyToID("_MirrorStencilRef");
    private static readonly int restoreStencilOp = Shader.PropertyToID("_MirrorRestoreStencilOp");
    private static readonly int background = Shader.PropertyToID("_MirrorBackground");
    private static readonly int reflectivity = Shader.PropertyToID("_MirrorReflectivity");
    private static readonly int tint = Shader.PropertyToID("_Tint");
    private static readonly int gameTint = Shader.PropertyToID("_BaceTex"); // the game's spelling

    private static readonly Dictionary<Material, Material> materials = []; // by the game's, for its tint
    private static Shader shader;

    public static void Load(string folder)
    {
        if (shader != null)
            return;
        string path = Path.Combine(folder, FileName);
        AssetBundle bundle = AssetBundle.LoadFromFile(path);
        if (bundle == null)
            throw new FileLoadException($"{FileName} has to be next to the plugin, in {folder}");
        shader = bundle.LoadAllAssets<Shader>().Single();
        bundle.Unload(false);
    }

    public static int StencilAtDepth(int depth) => 0x7F + depth;

    public static void SetBackground(CommandBuffer commands, Color linear) => commands.SetGlobalVector(background, linear);

    public static void SetReflectivity(CommandBuffer commands, float value) => commands.SetGlobalFloat(reflectivity, value);

    /// <summary>For the mirrors in a view. Depth: of the view, 0 for the camera's.</summary>
    public static void SetDepth(CommandBuffer commands, int depth)
    {
        bool inCameraView = depth == 0;
        int own = StencilAtDepth(depth + 1);
        commands.SetGlobalInteger(parentStencilRef, inCameraView ? own : StencilAtDepth(depth));
        commands.SetGlobalInteger(parentStencilComp, (int)(inCameraView ? CompareFunction.Always : CompareFunction.Equal));
        commands.SetGlobalInteger(enterStencilOp, (int)(inCameraView ? StencilOp.Replace : StencilOp.IncrementSaturate));
        commands.SetGlobalInteger(stencilRef, own);
        commands.SetGlobalInteger(restoreStencilOp, (int)(inCameraView ? StencilOp.Zero : StencilOp.DecrementSaturate));
    }

    /// <summary>In the view that StencilMirror.SetView has set.</summary>
    public static void Draw(CommandBuffer commands, Mirror_2DandOculus mirror, MirrorStep step)
    {
        (Renderer renderer, Material material) = MirrorViews.SurfaceOf(mirror);
        commands.DrawRenderer(renderer, MaterialFor(material), 0, (int)step);
    }

    private static Material MaterialFor(Material game)
    {
        if (materials.TryGetValue(game, out Material known))
            return known;
        Material material = new(shader);
        if (game.GetTexture(gameTint) is Texture texture && texture != null)
            material.SetTexture(tint, texture);
        // The game's shader uses the tiling of the reflection for the tint.
        material.SetTextureScale(tint, game.GetTextureScale(MirrorViews.MainTex));
        material.SetTextureOffset(tint, game.GetTextureOffset(MirrorViews.MainTex));
        return materials[game] = material;
    }
}
