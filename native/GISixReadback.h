// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
// Licensed under the GNU General Public License version 3, WITHOUT ANY WARRANTY. See LICENSE.txt.

// Reading a texture or a buffer back from the GPU without waiting for it (SPT50/Source/AsyncGPUReadback.cs): SPT 5.0's engine has no
// AsyncGPUReadback. D3D11 on the game's own device, on its render thread (OnReadbackEvent), independent of the ray
// tracing's D3D12 side. Event 1 (data = the request) copies the asked part into a staging resource; event 2 looks at every
// copy still on its way and takes the ones the GPU has finished. C# asks for the state each frame, reads the bytes and lets
// the request go.
// Included at the end of GISixRT.cpp.

namespace readback
{
enum State { kWaiting = 0, kDone = 1, kFailed = -1 };

struct Request
{
    ComPtr<ID3D11Resource> source;
    ComPtr<ID3D11Resource> staging;
    int mip, x, y, z, width, height, depth;   // a buffer: x = first byte, width = bytes
    bool isBuffer;
    int bytesPerTexel, format;
    std::vector<unsigned char> bytes;         // rows and slices without gaps
    std::atomic<int> state{kWaiting};
};

static std::vector<Request*> gCopying;        // render thread only

static int BytesPerTexel(DXGI_FORMAT format)
{
    switch (format)
    {
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: case DXGI_FORMAT_R32G32B32A32_FLOAT: case DXGI_FORMAT_R32G32B32A32_UINT: case DXGI_FORMAT_R32G32B32A32_SINT:
        return 16;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: case DXGI_FORMAT_R16G16B16A16_FLOAT: case DXGI_FORMAT_R16G16B16A16_UNORM: case DXGI_FORMAT_R16G16B16A16_UINT:
    case DXGI_FORMAT_R32G32_TYPELESS: case DXGI_FORMAT_R32G32_FLOAT: case DXGI_FORMAT_R32G32_UINT:
        return 8;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: case DXGI_FORMAT_R8G8B8A8_UNORM: case DXGI_FORMAT_R8G8B8A8_UNORM_SRGB: case DXGI_FORMAT_R8G8B8A8_UINT:
    case DXGI_FORMAT_B8G8R8A8_TYPELESS: case DXGI_FORMAT_B8G8R8A8_UNORM: case DXGI_FORMAT_B8G8R8A8_UNORM_SRGB:
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: case DXGI_FORMAT_R10G10B10A2_UNORM: case DXGI_FORMAT_R11G11B10_FLOAT:
    case DXGI_FORMAT_R16G16_TYPELESS: case DXGI_FORMAT_R16G16_FLOAT: case DXGI_FORMAT_R16G16_UNORM: case DXGI_FORMAT_R16G16_UINT:
    case DXGI_FORMAT_R32_TYPELESS: case DXGI_FORMAT_R32_FLOAT: case DXGI_FORMAT_R32_UINT: case DXGI_FORMAT_R32_SINT:
        return 4;
    case DXGI_FORMAT_R16_TYPELESS: case DXGI_FORMAT_R16_FLOAT: case DXGI_FORMAT_R16_UNORM: case DXGI_FORMAT_R16_UINT:
    case DXGI_FORMAT_R8G8_TYPELESS: case DXGI_FORMAT_R8G8_UNORM: case DXGI_FORMAT_R8G8_UINT:
        return 2;
    case DXGI_FORMAT_R8_TYPELESS: case DXGI_FORMAT_R8_UNORM: case DXGI_FORMAT_R8_UINT: case DXGI_FORMAT_A8_UNORM:
        return 1;
    default:
        return 0;
    }
}

static bool MakeStaging(Request& request, ID3D11Device* device)
{
    if (request.isBuffer)
    {
        ComPtr<ID3D11Buffer> source, staging;
        if (FAILED(request.source.As(&source))) return false;
        D3D11_BUFFER_DESC have;
        source->GetDesc(&have);
        if (request.x < 0 || request.width <= 0 || (UINT)(request.x + request.width) > have.ByteWidth) return false;
        D3D11_BUFFER_DESC want = {};
        want.ByteWidth = (UINT)request.width;
        want.Usage = D3D11_USAGE_STAGING;
        want.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(device->CreateBuffer(&want, nullptr, &staging))) return false;
        request.staging = staging;
        request.bytesPerTexel = 1;
        return true;
    }
    D3D11_RESOURCE_DIMENSION kind;
    request.source->GetType(&kind);
    if (kind == D3D11_RESOURCE_DIMENSION_TEXTURE3D)
    {
        ComPtr<ID3D11Texture3D> source, staging;
        if (FAILED(request.source.As(&source))) return false;
        D3D11_TEXTURE3D_DESC d;
        source->GetDesc(&d);
        request.format = (int)d.Format;
        request.bytesPerTexel = BytesPerTexel(d.Format);
        d.Width = request.width; d.Height = request.height; d.Depth = request.depth;
        d.MipLevels = 1;
        d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = 0;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        d.MiscFlags = 0;
        if (request.bytesPerTexel == 0 || FAILED(device->CreateTexture3D(&d, nullptr, &staging))) return false;
        request.staging = staging;
        return true;
    }
    if (kind == D3D11_RESOURCE_DIMENSION_TEXTURE2D && request.depth == 1)   // (one slice of an array: z)
    {
        ComPtr<ID3D11Texture2D> source, staging;
        if (FAILED(request.source.As(&source))) return false;
        D3D11_TEXTURE2D_DESC d;
        source->GetDesc(&d);
        if (d.SampleDesc.Count != 1) return false;
        request.format = (int)d.Format;
        request.bytesPerTexel = BytesPerTexel(d.Format);
        d.Width = request.width; d.Height = request.height;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Usage = D3D11_USAGE_STAGING;
        d.BindFlags = 0;
        d.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        d.MiscFlags = 0;
        if (request.bytesPerTexel == 0 || FAILED(device->CreateTexture2D(&d, nullptr, &staging))) return false;
        request.staging = staging;
        return true;
    }
    return false;
}

static void Copy(Request& request, ID3D11DeviceContext* context)
{
    D3D11_BOX box;
    UINT subresource = 0;
    if (request.isBuffer)
        box = { (UINT)request.x, 0, 0, (UINT)(request.x + request.width), 1, 1 };
    else
    {
        D3D11_RESOURCE_DIMENSION kind;
        request.source->GetType(&kind);
        bool volume = kind == D3D11_RESOURCE_DIMENSION_TEXTURE3D;
        UINT front = volume ? (UINT)request.z : 0;
        box = { (UINT)request.x, (UINT)request.y, front, (UINT)(request.x + request.width), (UINT)(request.y + request.height), front + (UINT)request.depth };
        subresource = (UINT)request.mip;
        if (!volume)
        {
            ComPtr<ID3D11Texture2D> source;
            request.source.As(&source);
            D3D11_TEXTURE2D_DESC d;
            source->GetDesc(&d);
            subresource += (UINT)request.z * d.MipLevels;
        }
    }
    context->CopySubresourceRegion(request.staging.Get(), 0, 0, 0, 0, request.source.Get(), subresource, &box);
    request.source.Reset();
}

// true = no longer on its way (read or failed)
static bool Take(Request& request, ID3D11DeviceContext* context)
{
    D3D11_MAPPED_SUBRESOURCE mapped;
    HRESULT result = context->Map(request.staging.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &mapped);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING) return false;
    if (FAILED(result))
    {
        request.state.store(kFailed);
        return true;
    }
    size_t row = (size_t)request.width * request.bytesPerTexel;
    request.bytes.resize(row * request.height * request.depth);
    unsigned char* to = request.bytes.data();
    for (int slice = 0; slice < request.depth; slice++)
        for (int line = 0; line < request.height; line++, to += row)
            memcpy(to, (const unsigned char*)mapped.pData + (size_t)slice * mapped.DepthPitch + (size_t)line * mapped.RowPitch, row);
    context->Unmap(request.staging.Get(), 0);
    request.staging.Reset();
    request.state.store(kDone);
    return true;
}

static void __stdcall OnReadbackEvent(int eventId, void* data)
{
    if (eventId == 1)
    {
        Request* request = (Request*)data;
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        request->source->GetDevice(&device);
        if (!device || !MakeStaging(*request, device.Get()))
        {
            request->source.Reset();
            request->state.store(kFailed);
            return;
        }
        device->GetImmediateContext(&context);
        Copy(*request, context.Get());
        gCopying.push_back(request);
        return;
    }
    if (gCopying.empty()) return;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    gCopying.front()->staging->GetDevice(&device);
    device->GetImmediateContext(&context);
    size_t kept = 0;
    for (Request* request : gCopying)
        if (!Take(*request, context.Get())) gCopying[kept++] = request;
    gCopying.resize(kept);
}
}   // namespace readback

RT_EXPORT void* RbEventFunc() { return (void*)&readback::OnReadbackEvent; }

// Main thread. The resource is held from here until its copy is made.
RT_EXPORT void* RbTexture(void* texture, int mip, int x, int width, int y, int height, int z, int depth)
{
    if (!texture || width <= 0 || height <= 0 || depth <= 0) return nullptr;
    auto* request = new readback::Request();
    request->source = (ID3D11Resource*)texture;
    request->mip = mip;
    request->x = x; request->width = width;
    request->y = y; request->height = height;
    request->z = z; request->depth = depth;
    request->isBuffer = false;
    request->bytesPerTexel = request->format = 0;
    return request;
}

RT_EXPORT void* RbBuffer(void* buffer, int first, int bytes)
{
    if (!buffer || bytes <= 0) return nullptr;
    auto* request = new readback::Request();
    request->source = (ID3D11Resource*)buffer;
    request->mip = 0;
    request->x = first; request->width = bytes;
    request->y = request->z = 0;
    request->height = request->depth = 1;
    request->isBuffer = true;
    request->bytesPerTexel = request->format = 0;
    return request;
}

// 0 on its way, 1 done, -1 failed; done: where the bytes are, how many, a texel's bytes and its DXGI format.
RT_EXPORT int RbState(void* request, void** bytes, int* size, int* bytesPerTexel, int* format)
{
    auto* r = (readback::Request*)request;
    int state = r->state.load();
    if (state != readback::kDone) return state;
    *bytes = r->bytes.data();
    *size = (int)r->bytes.size();
    *bytesPerTexel = r->bytesPerTexel;
    *format = r->format;
    return state;
}

// After its state is no longer 0.
RT_EXPORT void RbFree(void* request) { delete (readback::Request*)request; }
