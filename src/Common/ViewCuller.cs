using UnityEngine;
using UnityEngine.Rendering;

namespace CRC3D_RenderOptimize.Common;

/// <summary>A view inside the main camera's image, a mirror.</summary>
internal struct InnerView
{
    public long Key; // the same in every frame
    public int Mask; // layers
    public Vector4[] Planes;
    public Matrix4x4 ViewProjection; // as the GPU gets it
    public Vector4 Area; // first and last pixel, in rows of the depth buffer
    public int Mark; // its value in the stencil
}

/// <summary>
/// Hides in each of the inner views what cannot be seen there. All views of a frame are culled before the first is
/// drawn: Begin, then for each view Prepare and Unity's culling, then End. After the solid objects of a view are drawn
/// follows Test, with the number of the view in the order of Prepare, and after the last view Finish.
/// </summary>
internal abstract class ViewCuller
{
    /// <summary>Set by whoever hides objects. Null: everything in a view is drawn.</summary>
    public static ViewCuller Current;

    public abstract bool Enabled { get; }
    public abstract void Begin();
    public abstract void Prepare(in InnerView view);
    public abstract void End();
    public abstract void Test(CommandBuffer commands, int view);
    public abstract void Finish(CommandBuffer commands);
}
