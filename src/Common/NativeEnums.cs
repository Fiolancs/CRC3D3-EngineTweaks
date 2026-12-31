// Compiled by both sides, so that the numbers are the same: C++ includes this file, and only there __LINE__ is defined.
#if __LINE__
#define internal
#else
namespace CRC3D3_EngineTweaks.Common
{
#endif

    // What Unity passes to the DLL. Smaller numbers are the commands to draw.
    internal enum PluginEvent : int
    {
        COLLECT_COUNTS = 4096,
        BEGIN_MIRRORS_TIME,
        END_MIRRORS_TIME,
        BEGIN_MAIN_CAMERA_TIME,
        END_MAIN_CAMERA_TIME
    };

    internal enum GpuClock : int { MIRRORS_CLOCK, MAIN_CAMERA_CLOCK };

    // The first two are for a mirror with its own depth, the others for the view it is in.
    internal enum Step : int
    {
        ENTER,          // prepares the visible part of a mirror for its reflection
        RESTORE,        // finishes the reflection and closes the mirror
        DEPTH_PREPASS,  // puts the surfaces of all mirrors in the depth buffer
        COUNT,          // only counts the visible pixels
        STEP_COUNT
    };

#if __LINE__
#undef internal
#else
}
#endif
