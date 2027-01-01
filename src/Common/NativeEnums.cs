// Compiled by both sides, so that the numbers are the same: C++ includes this file, and only there __LINE__ is defined.
#if __LINE__
#define internal
#else
namespace CRC3D3_EngineTweaks.Common
{
#endif

    // What Unity passes to the DLL.
    internal enum PluginEvent : int
    {
        COLLECT_COUNTS,
        BEGIN_COUNT,    // with the index from CounterPrepare
        END_COUNT,
        BEGIN_MIRRORS_TIME,
        END_MIRRORS_TIME,
        BEGIN_MAIN_CAMERA_TIME,
        END_MAIN_CAMERA_TIME
    };

    internal enum GpuClock : int { MIRRORS_CLOCK, MAIN_CAMERA_CLOCK };

#if __LINE__
#undef internal
#else
}
#endif
