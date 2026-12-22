// Meshes cut into small parts, for the views in culling.cpp.
#pragma once
#include <d3d11.h>

struct Box { float center[3], extents[3]; }; // for objects, a negative extents[0] is a sphere of that radius

namespace Clusters
{
// Render thread, once per frame: copies meshes that were asked for, and hands those that have arrived to a worker.
void Update(ID3D11Device* device, ID3D11DeviceContext* context);
// Render thread: all parts so far. Null if there are none.
ID3D11ShaderResourceView* Parts(ID3D11Device* device, ID3D11DeviceContext* context);
}
