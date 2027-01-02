// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

// TraceSixRT.dll (source file GISixRT.cpp) - TraceSix's hardware ray tracing.
//
// Tarkov renders with D3D11; hardware ray tracing is D3D12 (DXR). As the FSR4 bridge does, this keeps a private
// D3D12 device on the game's adapter beside Unity's D3D11 one, swaps textures with it through shared resources
// and syncs the two through one shared fence (the waits are on the GPU; the CPU does not block in a frame).
//
// The map's static meshes (TraceSix's own list, the one its voxel world is
// built from, plus the terrain as triangles) are copied into ray tracing structures; every frame TraceSix's
// RTRAYS pass makes rays from the picture, this traces them (GISixRTTrace.hlsl, inline ray queries) and hands
// back where each ended, the facing there and whether the sun reaches it, and TraceSix's RTSHADE pass lights the
// ends. What it reports: how long the copy and the build take, what they hold in video memory, and what a
// frame's rays cost on the GPU (timestamps around the dispatch).
//
// Called from C# (GiRt.cs) through exports and render-thread events (IssuePluginEvent): event 1 builds
// the scene, 3 lets it go, 16 + slot traces a frame with the parameters C# left in that slot. Nothing here
// touches Unity's API; it only takes D3D11 resources' pointers.

#include <windows.h>
#include <d3d11_4.h>
#include <d3d12.h>
#include <dxgi1_4.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <array>
#include <string>
#include <vector>
#include <unordered_map>

#include "build/GISixRTTrace.h"   // g_GISixRTTrace: the trace shader as DXIL (build.bat compiles it)
#include "build/GISixRTAo.h"      // g_GISixRTAo: its CSAo, the ray-traced ambient occlusion
#include "build/GISixRTRefl.h"    // g_GISixRTRefl: its CSRefl, SSRSix's off-screen reflection rays
#include "build/GISixRTCells.h"   // g_GISixRTCells: its CSCells, the light cells' rays
#include "build/GISixRTPanel.h"   // g_GISixRTPanel: its CSPanel, the shadow rays toward the glowing panels
#include "build/GISixRTSun.h"     // g_GISixRTSun: its CSSun, the sun's shadow for the picture
#include "build/GISixRTSunMap.h"  // g_GISixRTSunMap: its CSSunMap, the fog's sun shadow map
#include "build/GISixRTWind.h"     // g_GISixRTWind: GISixRTWind.hlsl's CSWind, the trees' wind

using Microsoft::WRL::ComPtr;
#define RT_EXPORT extern "C" __declspec(dllexport)

//--- log, drained by C# ---------------------------------------------------------------------------------
static std::mutex gLogMutex;
static std::deque<std::string> gLogLines;
static void Log(const char* fmt, ...)
{
    char buf[1536];
    va_list a;
    va_start(a, fmt);
    vsnprintf(buf, sizeof(buf), fmt, a);
    va_end(a);
    std::lock_guard<std::mutex> l(gLogMutex);
    if (gLogLines.size() > 256) gLogLines.pop_front();
    gLogLines.emplace_back(buf);
}
// the every-300-frames GPU time / video memory lines only with C#'s "Debug Log" (RtSetVerbose); the numbers
// still go to gStats either way
static volatile int gVerbose = 0;
static double NowMs()
{
    static LARGE_INTEGER f = {};
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    LARGE_INTEGER t;
    QueryPerformanceCounter(&t);
    return 1000.0 * (double)t.QuadPart / (double)f.QuadPart;
}

//--- status ---------------------------------------------------------------------------------------------
enum { RT_NONE = 0, RT_READY = 1, RT_NO_DEVICE = -1, RT_NO_DXR = -2, RT_NO_INTEROP = -3, RT_BUILD_FAILED = -4, RT_CRASHED = -5 };
static std::atomic<int> gStatus{RT_NONE};
static std::atomic<int> gSceneReady{0};
static std::recursive_mutex gRender;
static float gStats[24];   // read by C# (RtGetStats): see BuildScene / Trace

//--- devices --------------------------------------------------------------------------------------------
static ComPtr<ID3D11Device> g11;
static ComPtr<ID3D11Device1> g11_1;
static ComPtr<ID3D11Device5> g11_5;
static ComPtr<ID3D11DeviceContext> gCtx11;
static ComPtr<ID3D11DeviceContext4> gCtx11_4;
static ComPtr<ID3D12Device5> g12;
// The video memory read-out: this process's use (the game's D3D11 and this side together) against the budget
// Windows gives it - past the budget Windows moves memory out to system RAM, which stalls frames. Sampled every trace.
static ComPtr<IDXGIAdapter3> gAdapter3;
static double gVramPeak = 0.0, gVramSysPeak = 0.0, gVramBudgetMin = 0.0;
static int gVramOver = 0, gVramN = 0;

static bool VramNow(double& usedGB, double& budgetGB, double& sysGB)
{
    if (!gAdapter3) return false;
    DXGI_QUERY_VIDEO_MEMORY_INFO l = {}, n = {};
    if (FAILED(gAdapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &l))) return false;
    if (FAILED(gAdapter3->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, &n))) n.CurrentUsage = 0;
    const double gb = 1.0 / (1024.0 * 1024.0 * 1024.0);
    usedGB = (double)l.CurrentUsage * gb;
    budgetGB = (double)l.Budget * gb;
    sysGB = (double)n.CurrentUsage * gb;
    return true;
}

// No video-memory check before the scene build: the budget Windows gives is no guide to what fits (it refused cards with room).
// VramNow is for the log lines.
static ComPtr<ID3D12CommandQueue> gQueue;     // the scene builds
static ComPtr<ID3D12CommandQueue> gCompute;   // the traces (a compute queue, which the GPU can run beside D3D11's drawing)
static ComPtr<ID3D12Fence> gFence12;
static ComPtr<ID3D11Fence> gFence11;
static UINT64 gFenceValue = 0;
// where the shared fence's hand-overs stood, for the drop-out watch (written on the render thread, read on the watch's)
static std::atomic<UINT64> gLastSignal11{0}, gLastWait11{0}, gLastSignal12{0};
static volatile char gSignalBy[256];   // who signals each value (by its low byte): 1 the game's device, 2 our trace queue, 3 WaitIdle
static void Signal11(UINT64 v) { gSignalBy[v & 255] = 1; gLastSignal11 = v; gCtx11_4->Signal(gFence11.Get(), v); }
static void Wait11(UINT64 v) { gLastWait11 = v; gCtx11_4->Wait(gFence11.Get(), v); }
static void Signal12(UINT64 v) { gSignalBy[v & 255] = 2; gLastSignal12 = v; gCompute->Signal(gFence12.Get(), v); }
static HANDLE gFenceEvent = nullptr;

// Step markers: each list of ours writes, at the start of every step, that step's number into memory the CPU reads, and when all before
// it is done the number of the last one done. When our work stops, the report names the step - also while the device still stands and on
// drivers without DRED. A row per list, reused in turn. Written on the render thread, read by the drop-out watch.
static const int kMarkRows = 32, kMarkSteps = 48;
struct MarkRow { const char* list = nullptr; UINT64 done = 0; int n = 0; const char* step[kMarkSteps] = {}; int arg[kMarkSteps] = {}; };
static MarkRow gMarkRow[kMarkRows];
static ComPtr<ID3D12Resource> gMarkBuf;
static volatile UINT32* gMarkMem = nullptr;   // 2 a row: the step begun, the last step done
static int gMarkNext = 0;
static std::pair<void*, int> gMarkOf[16];     // each list's row while it is recorded
static int MarkRowOf(ID3D12GraphicsCommandList4* L)
{
    for (auto& e : gMarkOf) if (e.first == (void*)L) return e.second;
    return -1;
}
static void MarkWrite(ID3D12GraphicsCommandList4* L, int row, int begun, int done)
{
    D3D12_WRITEBUFFERIMMEDIATE_PARAMETER p[2] = {};
    D3D12_WRITEBUFFERIMMEDIATE_MODE m[2] = { D3D12_WRITEBUFFERIMMEDIATE_MODE_MARKER_OUT, D3D12_WRITEBUFFERIMMEDIATE_MODE_MARKER_IN };
    D3D12_GPU_VIRTUAL_ADDRESS at = gMarkBuf->GetGPUVirtualAddress() + 8ull * row;
    p[0].Dest = at + 4; p[0].Value = (UINT32)done;
    p[1].Dest = at; p[1].Value = (UINT32)begun;
    L->WriteBufferImmediate(begun > 0 ? 2 : 1, p, m);
}
// A list just reset: its row (what: static text).
static void MarkBegin(ID3D12GraphicsCommandList4* L, const char* what)
{
    if (!gMarkMem) return;
    int row = gMarkNext++ % kMarkRows;
    MarkRow& r = gMarkRow[row];
    r.list = what; r.done = 0; r.n = 0;
    gMarkMem[2 * row] = gMarkMem[2 * row + 1] = 0;
    for (auto& e : gMarkOf) if (e.first == (void*)L || !e.first) { e = { (void*)L, row }; return; }
}
static void Mark(ID3D12GraphicsCommandList4* L, const char* step, int arg = -1)
{
    int row = gMarkMem ? MarkRowOf(L) : -1;
    if (row < 0) return;
    MarkRow& r = gMarkRow[row];
    if (r.n >= kMarkSteps) return;
    r.step[r.n] = step; r.arg[r.n] = arg;
    r.n++;
    MarkWrite(L, row, r.n, r.n - 1);
}
static void MarkEnd(ID3D12GraphicsCommandList4* L)
{
    int row = gMarkMem ? MarkRowOf(L) : -1;
    if (row >= 0) MarkWrite(L, row, 0, gMarkRow[row].n);
}
// The lists sent since the last call: done at fence value v.
static void MarkSent(UINT64 v) { for (MarkRow& r : gMarkRow) if (r.list && r.done == 0) r.done = v; }

// Our device lost - a GPU reset (TDR), the driver's
// or ours - or our GPU work stalled for good: the ray tracing stops for the session. Nothing is rebuilt (seconds of GPU work
// straight after a reset is how one reset becomes the next) and nothing more is sent or waited for (OnRenderEvent).
static bool DeviceLost() { return g12 && FAILED(g12->GetDeviceRemovedReason()); }
static bool gGaveUp = false;
// DRED, the
// D3D12 runtime's own crash record: switched on before our device is made (it holds for D3D12 devices made after it in this
// process), read when our work stalls or our device is lost - each command list that had not finished and the step it was at
// (auto-breadcrumbs), and for a page fault the address and the named resources round it. It has nothing to give while the
// device stands, so a stall our 10 s wait gave up on removes our device first (RemoveDevice: the ray tracing is over for the
// session anyway; a removed device's fences read as done, which may also free the game's own wait on ours). Written to the log
// AND to TraceSixRT-gpu-report.txt beside this DLL: the game may not live long enough for C# to collect the log lines.
static bool gDredOn = false;
static void Name(ID3D12Object* o, const wchar_t* n) { if (o) o->SetName(n); }
static void DredEnable()
{
    static bool tried = false;
    if (tried) return;
    tried = true;
    ComPtr<ID3D12DeviceRemovedExtendedDataSettings> s;
    if (FAILED(D3D12GetDebugInterface(IID_PPV_ARGS(&s)))) { Log("[TraceSixRT] GPU crash report (DRED): not available on this system."); return; }
    s->SetAutoBreadcrumbsEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    s->SetPageFaultEnablement(D3D12_DRED_ENABLEMENT_FORCED_ON);
    gDredOn = true;
}
static const char* DredOp(D3D12_AUTO_BREADCRUMB_OP op)
{
    switch (op)
    {
    case D3D12_AUTO_BREADCRUMB_OP_DISPATCH: return "Dispatch (a trace)";
    case D3D12_AUTO_BREADCRUMB_OP_COPYBUFFERREGION: return "CopyBufferRegion";
    case D3D12_AUTO_BREADCRUMB_OP_COPYTEXTUREREGION: return "CopyTextureRegion";
    case D3D12_AUTO_BREADCRUMB_OP_COPYRESOURCE: return "CopyResource";
    case D3D12_AUTO_BREADCRUMB_OP_RESOURCEBARRIER: return "ResourceBarrier";
    case D3D12_AUTO_BREADCRUMB_OP_BUILDRAYTRACINGACCELERATIONSTRUCTURE: return "BuildRaytracingAccelerationStructure";
    case D3D12_AUTO_BREADCRUMB_OP_COPYRAYTRACINGACCELERATIONSTRUCTURE: return "CopyRaytracingAccelerationStructure";
    case D3D12_AUTO_BREADCRUMB_OP_EMITRAYTRACINGACCELERATIONSTRUCTUREPOSTBUILDINFO: return "EmitRaytracingAccelerationStructurePostbuildInfo";
    case D3D12_AUTO_BREADCRUMB_OP_RESOLVEQUERYDATA: return "ResolveQueryData";
    case D3D12_AUTO_BREADCRUMB_OP_CLEARUNORDEREDACCESSVIEW: return "ClearUnorderedAccessView";
    default: return "another step";
    }
}
static FILE* gReport = nullptr;
static void SceneReport();   // (what was in the scene: below the scene)
static std::mutex gReportMutex;   // (the drop-out watch's thread and the render thread's GiveUp)
static bool gReportedOnce = false;
static const char* RemovedName(HRESULT h)
{
    switch ((unsigned long)h)
    {
    case 0x00000000ul: return "standing";
    case 0x887A0005ul: return "DEVICE_REMOVED";
    case 0x887A0006ul: return "DEVICE_HUNG: its own work hung or read bad memory";
    case 0x887A0007ul: return "DEVICE_RESET: reset for another device's fault";
    case 0x887A0020ul: return "DRIVER_INTERNAL_ERROR";
    default: return "other";
    }
}
static void ReportLine(const char* fmt, ...)
{
    char buf[1024];
    va_list a;
    va_start(a, fmt);
    vsnprintf(buf, sizeof(buf), fmt, a);
    va_end(a);
    Log("%s", buf);
    if (gReport) { fprintf(gReport, "%s\n", buf); fflush(gReport); }
}
// What the card was at in our lists (reached: the shared fence's last value).
static void MarkReport(UINT64 reached)
{
    if (!gMarkMem) { ReportLine("[TraceSixRT] Steps: this driver writes no step markers."); return; }
    int open = 0;
    for (int k = 0; k < kMarkRows; k++)
    {
        int row = (gMarkNext + k) % kMarkRows;   // (oldest first)
        const MarkRow& r = gMarkRow[row];
        if (!r.list || (r.done != 0 && r.done <= reached)) continue;
        int begun = (int)gMarkMem[2 * row], done = (int)gMarkMem[2 * row + 1];
        if (begun > r.n || done > r.n || begun < 0 || done < 0) continue;
        if (r.n > 0 && done >= r.n) continue;
        open++;
        if (begun == 0) { ReportLine("[TraceSixRT] Steps: list '%s' (for step %llu, %d steps) had not begun.", r.list, r.done, r.n); continue; }
        char at[600];
        int len = 0;
        for (int i = done; i < begun && i < r.n && len < 480; i++)
            len += snprintf(at + len, sizeof(at) - len, r.arg[i] >= 0 ? "%s%s (%d)" : "%s%s", i > done ? ", " : "", r.step[i], r.arg[i]);
        ReportLine("[TraceSixRT] Steps: list '%s' (for step %llu) had done %d of its %d steps; begun and not done: %s.", r.list, r.done, done, r.n, len > 0 ? at : "none");
    }
    if (!open) ReportLine("[TraceSixRT] Steps: every list of ours had finished.");
}
static UINT64 gMarkReached = 0;   // (the fence's last value before a removal sets it to UINT64_MAX)
static void DredReport(const char* why, ID3D12Device* dev12, ID3D11Device* dev11, const char* note1 = nullptr, const char* note2 = nullptr)
{
    std::lock_guard<std::mutex> lock(gReportMutex);
    wchar_t path[MAX_PATH] = {};
    HMODULE m = nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&DredReport, &m)
        && GetModuleFileNameW(m, path, MAX_PATH))
    {
        wchar_t* s = wcsrchr(path, L'\\');
        if (s) { wcscpy_s(s + 1, MAX_PATH - (s + 1 - path), L"TraceSixRT-gpu-report.txt"); _wfopen_s(&gReport, path, gReportedOnce ? L"a" : L"w"); }
    }
    gReportedOnce = true;
    if (gReport)
    {
        SYSTEMTIME st;
        GetLocalTime(&st);
        fprintf(gReport, "TraceSixRT GPU report, %04d-%02d-%02d %02d:%02d:%02d.%03d. %s.\n", st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, why);
        if (gAdapter3) { DXGI_ADAPTER_DESC ad = {}; gAdapter3->GetDesc(&ad); fprintf(gReport, "GPU: %ls\n", ad.Description); }
    }
    HRESULT r12 = dev12 ? dev12->GetDeviceRemovedReason() : S_OK, r11 = dev11 ? dev11->GetDeviceRemovedReason() : S_OK;
    ReportLine("[TraceSixRT] GPU crash report: TraceSix's D3D12 device 0x%08lX (%s); the game's D3D11 device 0x%08lX (%s).",
               (unsigned long)r12, RemovedName(r12), (unsigned long)r11, RemovedName(r11));
    if (note1) ReportLine("%s", note1);
    if (note2) ReportLine("%s", note2);
    MarkReport(gMarkReached);
    SceneReport();
    if (!gDredOn || !dev12) ReportLine("[TraceSixRT] GPU crash report: DRED was not on.");
    else
    {
        ComPtr<ID3D12DeviceRemovedExtendedData> dred;
        if (FAILED(dev12->QueryInterface(IID_PPV_ARGS(&dred)))) ReportLine("[TraceSixRT] GPU crash report: no DRED interface on this device.");
        else
        {
            D3D12_DRED_AUTO_BREADCRUMBS_OUTPUT bc = {};
            HRESULT hb = dred->GetAutoBreadcrumbsOutput(&bc);
            if (FAILED(hb)) ReportLine("[TraceSixRT] GPU crash report: no step record (0x%08lX).", (unsigned long)hb);
            else
            {
                int shown = 0;
                for (const D3D12_AUTO_BREADCRUMB_NODE* n = bc.pHeadAutoBreadcrumbNode; n && shown < 8; n = n->pNext)
                {
                    UINT32 done = n->pLastBreadcrumbValue ? *n->pLastBreadcrumbValue : 0;
                    if (done >= n->BreadcrumbCount) continue;   // finished
                    shown++;
                    ReportLine("[TraceSixRT] GPU crash report: command list '%ls' (queue '%ls') stopped after %u of its %u steps; the next: %s.",
                               n->pCommandListDebugNameW ? n->pCommandListDebugNameW : L"?", n->pCommandQueueDebugNameW ? n->pCommandQueueDebugNameW : L"?",
                               done, n->BreadcrumbCount, n->pCommandHistory ? DredOp(n->pCommandHistory[done]) : "?");
                }
                if (shown == 0) ReportLine("[TraceSixRT] GPU crash report: every command list it recorded had finished.");
            }
            D3D12_DRED_PAGE_FAULT_OUTPUT pf = {};
            HRESULT hp = dred->GetPageFaultAllocationOutput(&pf);
            if (SUCCEEDED(hp) && pf.PageFaultVA != 0)
            {
                ReportLine("[TraceSixRT] GPU crash report: page fault at GPU address 0x%llX.", (unsigned long long)pf.PageFaultVA);
                int k = 0;
                for (const D3D12_DRED_ALLOCATION_NODE* a = pf.pHeadExistingAllocationNode; a && k < 8; a = a->pNext, k++)
                    ReportLine("[TraceSixRT]   near it (in use): %ls", a->ObjectNameW ? a->ObjectNameW : L"(unnamed)");
                k = 0;
                for (const D3D12_DRED_ALLOCATION_NODE* a = pf.pHeadRecentFreedAllocationNode; a && k < 8; a = a->pNext, k++)
                    ReportLine("[TraceSixRT]   near it (freed just before): %ls", a->ObjectNameW ? a->ObjectNameW : L"(unnamed)");
            }
            else ReportLine("[TraceSixRT] GPU crash report: no page fault recorded.");
        }
    }
    if (gReport) { fclose(gReport); gReport = nullptr; }
}
static void GiveUp(const char* why)
{
    if (gStatus == RT_CRASHED) return;
    Log("[TraceSixRT] %s: the ray tracing is off until the game restarts (TraceSix's voxel light takes over).", why);
    gGaveUp = true;
    gStatus = RT_CRASHED;
    gSceneReady = 0;
    { UINT64 c = gFence12 ? gFence12->GetCompletedValue() : 0; if (c != UINT64_MAX) gMarkReached = c; }
    // the GPU report (DRED): a stall first removes our device, or DRED has nothing to give
    if (g12 && !DeviceLost()) g12->RemoveDevice();
    DredReport(why, g12.Get(), g11.Get());
}

// The report the moment the GPU drops out: the game dies a second or two after its own device fails, before
// OnRenderEvent would see ours lost. A removed D3D12 device signals its fences to UINT64_MAX; the game's D3D11 device (free-
// threaded) is asked every 100 ms - a reset of only its work can leave ours standing. One watch a process.
static void StartLostWatch()
{
    static bool started = false;
    if (started || !g12 || !g11) return;
    started = true;
    struct Watch { decltype(g12) d12; ComPtr<ID3D11Device> d11; ComPtr<ID3D12Fence> fence, shared; HANDLE ev; };
    Watch* w = new Watch{ g12, g11, nullptr, gFence12, CreateEventW(nullptr, TRUE, FALSE, nullptr) };
    if (!w->ev || FAILED(w->d12->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&w->fence)))
        || FAILED(w->fence->SetEventOnCompletion(UINT64_MAX, w->ev)))
    {
        Log("[TraceSixRT] GPU drop-out watch: could not start.");
        if (w->ev) CloseHandle(w->ev);
        delete w;
        return;
    }
    HANDLE t = CreateThread(nullptr, 0, [](LPVOID p) -> DWORD
    {
        Watch* w = (Watch*)p;
        // The shared fence read every poll: a removed device sets it to UINT64_MAX, so the last value before that is kept.
        // Work sent and the fence standing still for kStuck polls (counted in polls: a sleeping PC's hours do not count) = the card's queue
        // is stuck without the driver resetting it, the game frozen in it for good: our device is taken away - its fences then read as
        // done, which may let the game go on without the ray tracing.
        UINT64 seen = 0;
        ULONGLONG seenAt = GetTickCount64();
        const int kStuck = 120;
        int polls = 0;
        bool stuck = false;
        while (WaitForSingleObject(w->ev, 100) != WAIT_OBJECT_0
               && SUCCEEDED(w->d11->GetDeviceRemovedReason()) && SUCCEEDED(w->d12->GetDeviceRemovedReason()))
        {
            UINT64 c = w->shared ? w->shared->GetCompletedValue() : 0;
            if (c != UINT64_MAX && c != seen) { seen = c; seenAt = GetTickCount64(); polls = 0; }
            else if (c != UINT64_MAX && (gLastSignal12 > c || gLastSignal11 > c)) { if (++polls >= kStuck) { stuck = true; break; } }
            else polls = 0;
        }
        gMarkReached = seen;
        unsigned long long still = GetTickCount64() - seenAt;
        UINT64 waited = gLastWait11, handed = gLastSignal11, traced = gLastSignal12;
        char fence[360], verdict[300];
        snprintf(fence, sizeof(fence), "[TraceSixRT] GPU drop-out: the shared fence was last at %llu, unchanged for the %llu ms before the drop-out; the game's device "
                 "last handed over %llu and last waited for %llu; TraceSix's ray-tracing queue last signals %llu.", seen, still, handed, waited, traced);
        // The card runs frames behind what was sent: the step after the last one reached says who stopped (the values are given out in order).
        int by = gSignalBy[(seen + 1) & 255];
        if (seen + 1 > handed && seen + 1 > traced)
            snprintf(verdict, sizeof(verdict), "[TraceSixRT] GPU drop-out: every step sent had been reached.");
        else if (by == 1)
            snprintf(verdict, sizeof(verdict), "[TraceSixRT] GPU drop-out: the next step (%llu) was the game's device handing over to TraceSix: the game's device "
                     "stopped in its own drawing before it, with TraceSix's ray tracing done.", seen + 1);
        else if (by == 2)
            snprintf(verdict, sizeof(verdict), "[TraceSixRT] GPU drop-out: the next step (%llu) was TraceSix's ray-tracing result: TraceSix's ray tracing had "
                     "not delivered it.", seen + 1);
        else
            snprintf(verdict, sizeof(verdict), "[TraceSixRT] GPU drop-out: the next step (%llu) was TraceSix waiting out its own queues (%d).", seen + 1, by);
        DredReport(stuck ? "The GPU stood still (seen by the watch)" : "The GPU dropped out (seen by the watch)", w->d12.Get(), w->d11.Get(), fence, verdict);
        if (SUCCEEDED(w->d12->GetDeviceRemovedReason()))
        {
            w->d12->RemoveDevice();   // DRED's step record is only there once the device is removed
            Sleep(200);
            DredReport("TraceSix's ray-tracing device stopped by the watch to read its step record", w->d12.Get(), w->d11.Get());
        }
        return 0;
    }, w, 0, nullptr);
    if (t) CloseHandle(t);
    else Log("[TraceSixRT] GPU drop-out watch: no thread.");
}

// The CPU waits until the D3D12 side has reached v. Until it is reached, or our device is lost, or 10 s have gone by (a hang the
// driver did not reset). false: not reached - the caller must then NOT reset or free what that work uses. (Giving up
// sooner and going on resets or frees command memory the GPU is still running - on AMD a page fault, a driver crash - whenever
// the GPU falls that far behind; video memory paging on an 8 GB card does it.)
static bool WaitFenceCpu(UINT64 v)
{
    if (!gFence12) return false;
    for (int waited = 0; gFence12->GetCompletedValue() < v; waited += 250)
    {
        if (DeviceLost() || waited >= 10000) return false;
        gFence12->SetEventOnCompletion(v, gFenceEvent);
        WaitForSingleObject(gFenceEvent, 250);
    }
    return !DeviceLost();
}

// Both queues done with everything sent so far - one after the other, so the fence they share only rises. false: they are
// not (GiveUp has been called; leave everything they use alone).
static bool WaitIdle()
{
    if (!gFence12) return true;
    for (ID3D12CommandQueue* q : { gCompute.Get(), gQueue.Get() })
    {
        if (!q) continue;
        UINT64 v = ++gFenceValue;
        gSignalBy[v & 255] = 3; q->Signal(gFence12.Get(), v);
        if (!WaitFenceCpu(v)) { GiveUp(DeviceLost() ? "Our D3D12 device was lost" : "The GPU did not finish our work within 10 s"); return false; }
    }
    return true;
}

static void DropScene();
static void DropPipeline();
static void DropDynamic();

static ComPtr<ID3D12Resource> MakeBuffer(UINT64 size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES state, D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAG_NONE);
static bool EnsureDevices(ID3D11Resource* anyUnityResource)
{
    if (!anyUnityResource) return false;
    ComPtr<ID3D11Device> cur;
    anyUnityResource->GetDevice(&cur);
    if (g12 && cur.Get() == g11.Get() && SUCCEEDED(g12->GetDeviceRemovedReason())) return true;
    if (gStatus == RT_NO_DXR || gStatus == RT_NO_INTEROP || gStatus == RT_NO_DEVICE || gStatus == RT_CRASHED) return false;   // said once, not every frame
    // ours lost: not made again (GiveUp); only a new D3D11 device of the game's, ours alive, starts over
    if (DeviceLost())
    {
        char why[96];
        snprintf(why, sizeof(why), "Our D3D12 device was lost (0x%08lX)", (unsigned long)g12->GetDeviceRemovedReason());
        GiveUp(why);
        return false;
    }
    if (g12)
    {
        Log("[TraceSixRT] the game's D3D11 device changed or ours was lost (0x%08lX): starting over, the scene must be built again",
            (unsigned long)g12->GetDeviceRemovedReason());
        DropScene();
        DropPipeline();
        gQueue.Reset(); gCompute.Reset(); gFence12.Reset(); gFence11.Reset(); g12.Reset();
    }
    g11 = cur;
    g11->GetImmediateContext(&gCtx11);
    if (FAILED(g11.As(&g11_1)) || FAILED(g11.As(&g11_5)) || FAILED(gCtx11.As(&gCtx11_4)))
    {
        Log("[TraceSixRT] D3D11.4 interfaces missing: no fence interop on this system");
        gStatus = RT_NO_INTEROP;
        return false;
    }
    ComPtr<IDXGIDevice> dxgi;
    ComPtr<IDXGIAdapter> adapter;
    if (FAILED(g11.As(&dxgi)) || FAILED(dxgi->GetAdapter(&adapter))) { gStatus = RT_NO_DEVICE; return false; }
    if (FAILED(adapter.As(&gAdapter3))) gAdapter3.Reset();
    double vu0 = 0.0, vb0 = 0.0, vs0 = 0.0;
    bool vram0 = VramNow(vu0, vb0, vs0);
    DredEnable();   // before the device: DRED holds for devices made after it
    ComPtr<ID3D12Device> dev;
    HRESULT hr = D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_12_0, IID_PPV_ARGS(&dev));
    if (FAILED(hr) || FAILED(dev.As(&g12)))
    {
        Log("[TraceSixRT] D3D12CreateDevice failed (0x%08lX)", (unsigned long)hr);
        gStatus = RT_NO_DEVICE;
        return false;
    }
    D3D12_FEATURE_DATA_D3D12_OPTIONS5 o5 = {};
    g12->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS5, &o5, sizeof(o5));
    DXGI_ADAPTER_DESC ad = {};
    adapter->GetDesc(&ad);
    char name[128] = {};
    WideCharToMultiByte(CP_UTF8, 0, ad.Description, -1, name, sizeof(name) - 1, nullptr, nullptr);
    if (o5.RaytracingTier < D3D12_RAYTRACING_TIER_1_1)
    {
        Log("[TraceSixRT] '%s' has no ray tracing tier 1.1 (tier %d): no hardware rays on this GPU / driver", name, (int)o5.RaytracingTier);
        g12.Reset();
        gStatus = RT_NO_DXR;
        return false;
    }
    D3D12_COMMAND_QUEUE_DESC qd = {};
    qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    g12->CreateCommandQueue(&qd, IID_PPV_ARGS(&gQueue));
    qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
    g12->CreateCommandQueue(&qd, IID_PPV_ARGS(&gCompute));
    Name(gQueue.Get(), L"TraceSix build queue");
    Name(gCompute.Get(), L"TraceSix trace queue");
    g12->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&gFence12));
    HANDLE h = nullptr;
    if (!gQueue || !gCompute || !gFence12 || FAILED(g12->CreateSharedHandle(gFence12.Get(), nullptr, GENERIC_ALL, nullptr, &h)) ||
        FAILED(g11_5->OpenSharedFence(h, IID_PPV_ARGS(&gFence11))))
    {
        if (h) CloseHandle(h);
        Log("[TraceSixRT] could not share a fence between D3D12 and D3D11");
        gStatus = RT_NO_INTEROP;
        return false;
    }
    CloseHandle(h);
    gFenceValue = 0;
    gMarkMem = nullptr;
    gMarkBuf.Detach();   // (never freed: the watch may read it)
    for (auto& e : gMarkOf) e = { nullptr, -1 };
    for (MarkRow& r : gMarkRow) r = MarkRow{};
    D3D12_FEATURE_DATA_D3D12_OPTIONS3 o3 = {};
    if (SUCCEEDED(g12->CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS3, &o3, sizeof(o3)))
        && (o3.WriteBufferImmediateSupportFlags & D3D12_COMMAND_LIST_SUPPORT_FLAG_COMPUTE))
    {
        gMarkBuf = MakeBuffer(8 * kMarkRows, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
        void* p = nullptr;
        if (gMarkBuf && SUCCEEDED(gMarkBuf->Map(0, nullptr, &p))) gMarkMem = (volatile UINT32*)p;
    }
    if (!gFenceEvent) gFenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    Log("[TraceSixRT] D3D12 device on '%s', ray tracing tier %d.%d", name, (int)o5.RaytracingTier / 10, (int)o5.RaytracingTier % 10);
    double vu1 = 0.0, vb1 = 0.0, vs1 = 0.0;
    if (vram0 && VramNow(vu1, vb1, vs1))
        Log("[TraceSixRT] Video memory of this process: %.2f GB before the D3D12 device, %.2f GB with it, of a %.2f GB budget (%.2f GB moved out to system memory).",
            vu0, vu1, vb1, vs1);
    else if (!gAdapter3) Log("[TraceSixRT] Video memory: no DXGI 1.4 adapter interface, no read-out.");
    StartLostWatch();
    return true;
}

//--- broken shapes ---------------------------------------------------------------------------------------
// A ray that enters an object placed with no size (or flat, or with a broken number) is turned into that object's space by an inverse
// that does not exist: endless and broken numbers, which RX 7000 cards are known to choke on (RayOk). Such objects stay out.
static std::atomic<int> gShapesOut{0};   // placements left out (this session)
static int gCornersMended = 0, gPartsOut = 0;   // the map's: corners with broken numbers, submeshes whose indices name corners past the mesh's
static const float kAwayPlace[12] = { 0.01f, 0, 0, 0, 0, 0.01f, 0, -5000.0f, 0, 0, 0.01f, 0 };
static bool Finite(float v) { UINT32 b; memcpy(&b, &v, 4); return (b & 0x7f800000u) != 0x7f800000u; }
static bool Placeable(const float* m)   // rows 0-2 of object-to-world
{
    for (int k = 0; k < 12; k++) if (!Finite(m[k])) return false;
    double big = 0.0;
    for (int c = 0; c < 3; c++)
    {
        double l = (double)m[c] * m[c] + (double)m[4 + c] * m[4 + c] + (double)m[8 + c] * m[8 + c];
        if (l > big) big = l;
        if (fabs(m[4 * c + 3]) > 1.0e6f) return false;
    }
    big = sqrt(big);
    double det = (double)m[0] * ((double)m[5] * m[10] - (double)m[6] * m[9]) - (double)m[1] * ((double)m[4] * m[10] - (double)m[6] * m[8])
               + (double)m[2] * ((double)m[4] * m[9] - (double)m[5] * m[8]);
    return big > 1.0e-4 && big < 1.0e6 && fabs(det) > 1.0e-7 * big * big * big;
}

//--- buffers --------------------------------------------------------------------------------------------
static ComPtr<ID3D12Resource> MakeBuffer(UINT64 size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES state, D3D12_RESOURCE_FLAGS flags)
{
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = heap;
    D3D12_RESOURCE_DESC rd = {};
    rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    rd.Width = size < 256 ? 256 : size;
    rd.Height = 1;
    rd.DepthOrArraySize = 1;
    rd.MipLevels = 1;
    rd.SampleDesc = {1, 0};
    rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    rd.Flags = flags;
    ComPtr<ID3D12Resource> r;
    if (FAILED(g12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &rd, state, nullptr, IID_PPV_ARGS(&r)))) return nullptr;
    return r;
}

static void UavBarrier(ID3D12GraphicsCommandList4* l, ID3D12Resource* r)
{
    D3D12_RESOURCE_BARRIER u = {};
    u.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;
    u.UAV.pResource = r;
    l->ResourceBarrier(1, &u);
}

static void Transition(ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES b, D3D12_RESOURCE_BARRIER& out)
{
    out = {};
    out.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    out.Transition.pResource = r; out.Transition.StateBefore = a; out.Transition.StateAfter = b;
    out.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
}

// One command list for the build (the CPU waits on it: the build happens once).
static ComPtr<ID3D12CommandAllocator> gBuildAlloc;
static ComPtr<ID3D12GraphicsCommandList4> gBuildList;
static void BeginBuildList()
{
    if (!gBuildAlloc) g12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&gBuildAlloc));
    else gBuildAlloc->Reset();
    if (!gBuildList) { g12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, gBuildAlloc.Get(), nullptr, IID_PPV_ARGS(&gBuildList)); Name(gBuildList.Get(), L"TraceSix scene build"); }
    else gBuildList->Reset(gBuildAlloc.Get(), nullptr);
}
// (false: the GPU did not get through it - GiveUp has been called; the build stops and frees nothing)
static bool SubmitBuildListAndWait()
{
    gBuildList->Close();
    ID3D12CommandList* l[] = { gBuildList.Get() };
    gQueue->ExecuteCommandLists(1, l);
    return WaitIdle();
}

// A D3D12 texture shared into D3D11 (see EnsureShared, with the per-frame trace).
struct SharedTex { ComPtr<ID3D12Resource> res12; ComPtr<ID3D11Texture2D> tex11; void* unity = nullptr; UINT w = 0, h = 0; DXGI_FORMAT fmt = DXGI_FORMAT_UNKNOWN; };
static bool EnsureShared(SharedTex& st, void* unityPtr, bool uav, const char* label);

//--- the scene (C# hands it over on the main thread; event 1 builds it on the render thread) ------------
#pragma pack(push, 4)
struct MeshDesc
{
    void* vb;          // ID3D11Buffer* of the stream that holds the positions
    void* ib;          // ID3D11Buffer* of the indices
    int stride;        // that stream's vertex size
    int posOffset;     // the position's offset in it
    int posFormat;     // 0 = 3 x float32, 1 = 3 (or 4) x float16
    int vertexCount;
    int index32;       // 1 = 32-bit indices, 0 = 16-bit
    int firstSub;      // its submeshes in the submesh list: [firstSub, firstSub + subCount)
    int subCount;
    int uvStride;      // the texture coordinate's stream's vertex size,
    int uvOffset;      //   its offset in it,
    int uvFormat;      //   0 = none, 1 = 2 x float32, 2 = 2 x float16, 3 = 2 x unorm16
    void* uvVb;        //   and that stream's ID3D11Buffer* (the position's own, or another)
    int colStride;     // the vertex colour (the painted materials' layer weights): its stream's vertex size,
    int colOffset;     //   its offset in it,
    int colFormat;     //   0 = none, 1 = 4 x unorm8, 2 = 4 x float32, 3 = 4 x float16, 4 = 4 x unorm16
    void* colVb;       //   and that stream's ID3D11Buffer*
};
#pragma pack(pop)
// flags: 1 = alpha-tested (traced as partly see-through), 2 = terrain (one-sided); tile: its material's tile in the atlas (-1 none)
struct SubDesc { int indexStart; int indexCount; int baseVertex; int flags; int tile; };
static std::vector<MeshDesc> gMeshIn;
static std::vector<SubDesc> gSubIn;
static std::vector<int> gInstMeshIn;
static std::vector<float> gInstMatIn;   // 12 per instance: rows 0-2 of the object-to-world matrix
static std::vector<int> gInstFlagsIn;   // per instance: 1 = part of a lamp's own fixture
// Material variants: copies of a mesh placed with other materials than its first copy (a red dumpster, a
// blue one). Each variant has its own geometry-table rows - the mesh's, with its own tiles - and its instances point
// there; the BLAS stays the mesh's. varMesh / varFirst per variant (its tiles at varTiles[varFirst..], one per listed
// submesh of its mesh), instVar per instance (-1 = the mesh's own rows).
static std::vector<int> gVarMeshIn, gVarFirstIn, gVarTilesIn, gInstVarIn;
static std::mutex gSceneMutex;

static ComPtr<ID3D12Resource> gPos, gIdx, gTlas, gInstBuf;
// Doors, trees: C# sends the placed instances that moved (RtUpdateInstances); the next trace writes their transforms into gInstDef
// and builds the top level anew into gTlasAlt, which then changes places with gTlas. Never in place, never PERFORM_UPDATE: the
// DXR spec's own advice for a top level, and rays still under way keep the one they started with.
static ComPtr<ID3D12Resource> gTlasAlt, gTlasUpd;       // the spare one; the build's scratch
static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS gTlasIn = {};
static std::vector<int> gInstSlot;                      // C#'s instance index -> its slot in gInstBuf (-1: not placed)
static std::mutex gInstMutex;
static std::vector<std::pair<int, std::array<float, 12>>> gInstPending;
static std::unordered_map<int, size_t> gInstPendingAt;   // instance index -> its entry (swaying trees send hundreds a frame)
static int gRefreshes = 0;
// The instances live in a default-heap buffer; a refresh copies the moved transforms in from a small upload
// buffer of the trace's ring slot (free again by then) - on the GPU, in order: the CPU never waits for the GPU (it
// would stall each time a door moved anywhere).
static ComPtr<ID3D12Resource> gInstDef;
static const int kMaxMoved = 4096;
// The instances holding see-through glass in a top level of their own (t25), over the same bottom levels: the rays' looks for
// glass (GlassThrough, GlassNearest) skip the rest of the map. Doors have glass too: refreshed when one of its instances moves.
static ComPtr<ID3D12Resource> gGlassTlas, gGlassAlt, gGlassDef, gGlassUpd;   // (built anew into the spare one, as gTlas)
static D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS gGlassIn = {};
static std::unordered_map<int, int> gGlassSlot;         // a slot in gInstDef -> its slot in gGlassDef
static std::atomic<int> gGlassWhole{0};                 // 1: the looks go through the whole map's top level (SixBench)
static ComPtr<ID3D12Resource> gInstUp[8];
// "Tree Wind": the trees near you bent per vertex by the game's own wind. C# marks the swaying trees' meshes before
// the build (RtSetWindMeshes: where each one's normal, uv0-uv2 and colour sit in its position stream, its listed submeshes'
// kinds); the build keeps 4 float4 a vertex of those (gWindAttr: normal + colour alpha, uv0, uv1.xyz + kind, uv2) and each
// one's geometry. Each sway frame (RtSetTreeWind) the nearest trees hold a slot: CSWind (GISixRTWind.hlsl, Nature/SpeedTreeEFT's
// shadow-caster vertex wind) writes their positions into the slot's buffer, a bottom level built over them stands in
// for the tree's own in its instance, and the top level is built again with the sway's transforms. A hit still finds its
// triangle's indices and texture coordinates through the instance's rows: the
// slot's geometry is the mesh's, in the same order.
struct WindMesh { UINT64 vBase = 0, aByte = 0; UINT verts = 0; D3D12_GPU_VIRTUAL_ADDRESS blas = 0; std::vector<D3D12_RAYTRACING_GEOMETRY_DESC> geos; };
static std::unordered_map<int, WindMesh> gWindMeshes;   // by mesh (as RtSetScene took them)
static std::vector<int> gInstMeshOf;                      // C#'s instance index -> its mesh
static ComPtr<ID3D12Resource> gWindAttr;
static std::vector<int> gWindDescIn, gWindKindsIn;        // RtSetWindMeshes, for the next build
static const int kWindRows = 73;                          // a tree's record: rows of 4 values (GISixRTWind.hlsl)
static const int kWindDesc = 17;                          // ints a mesh in RtSetWindMeshes
static const int kWindSlots = 32;
struct WindSlot
{
    int inst = -1, mesh = -1;   // its tree (C#'s instance index) and that one's mesh
    bool built = false;         // its bottom levels made for this tree
    int cur = 0;                // the one of the two in its instance: each sway frame builds the other anew
    ComPtr<ID3D12Resource> pos, blas[2], scratch;
    UINT64 posCap = 0, blasCap[2] = {}, scratchCap = 0;
};
static WindSlot gWindSlot[kWindSlots];
static std::mutex gWindMutex;
static std::vector<int> gWindInstIn;     // the last RtSetTreeWind: a tree's instance per slot (-1 none)
static std::vector<float> gWindRecIn;    // and their records
static bool gWindIn = false;
static ComPtr<ID3D12Resource> gWindUp[8];   // per ring slot: the records, then the instances' new bottom-level addresses
static ComPtr<ID3D12RootSignature> gRootWind;
static ComPtr<ID3D12PipelineState> gPsoWind;
static bool gWindFailed = false, gWindLogged = false;
static int gWindBuilds = 0;
static ComPtr<ID3D12Resource> gGeoBuf;   // per geometry: first index, first vertex, material tile, flags (the trace reads a hit's triangle through it)
// Materials: every vertex's texture coordinate (float2, alongside gPos), the tile table (2 float4 a tile) and the
// two atlases C# drew (RtSetMaterials; shared from D3D11 at the build, then only read here).
static ComPtr<ID3D12Resource> gUV, gTileBuf;
static ComPtr<ID3D12Resource> gCol;   // every vertex's colour (RGBA8, alongside gPos): the painted materials' layer weights
static SharedTex gAtlasTex, gAtlasLowTex;
static void* gMatAtlasIn = nullptr;
static void* gMatAtlasLowIn = nullptr;
static int gMatTileIn = 0, gMatColsIn = 0;
static std::vector<float> gMatTilesIn;
static int gMatTile = 0, gMatCols = 0, gMatTiles = 0;
// floats per tile in the table (three float4s: the kernel's gTiles[3 t .. 3 t + 2]): + the glow's tile and strength
static const int kTileFloats = 12;
static bool gDescDirty = false;   // the build changed what the descriptors name: rewritten before the next trace
static int gAtlasGen = 0;         // raised with every material upload: the scope's table names the atlases too
static std::vector<ComPtr<ID3D12Resource>> gBlasPools;   // the bottom-level structures, a buffer per build batch

static void DropScene()
{
    gSceneReady = 0;
    DropDynamic();
    gTlas.Reset(); gTlasAlt.Reset(); gInstBuf.Reset(); gBlasPools.clear(); gPos.Reset(); gIdx.Reset(); gGeoBuf.Reset();
    gUV.Reset(); gTileBuf.Reset(); gCol.Reset(); gAtlasTex = SharedTex{}; gAtlasLowTex = SharedTex{}; gMatTile = gMatCols = gMatTiles = 0; gDescDirty = true;
    gTlasUpd.Reset(); gInstSlot.clear(); gRefreshes = 0; gInstDef.Reset();
    gGlassTlas.Reset(); gGlassAlt.Reset(); gGlassDef.Reset(); gGlassUpd.Reset(); gGlassSlot.clear();
    for (auto& u : gInstUp) u.Reset();
    gWindMeshes.clear(); gInstMeshOf.clear(); gWindAttr.Reset(); gWindLogged = false;
    for (auto& w : gWindSlot) w = WindSlot{};
    for (auto& u : gWindUp) u.Reset();
    {
        std::lock_guard<std::mutex> lw(gWindMutex);
        gWindIn = false; gWindInstIn.clear(); gWindRecIn.clear();
    }
    std::lock_guard<std::mutex> l(gInstMutex);
    gInstPending.clear();
    gInstPendingAt.clear();
}

static float Half(UINT16 h)
{
    UINT32 s = (UINT32)(h & 0x8000u) << 16, e = (h >> 10) & 0x1fu, m = h & 0x3ffu, f;
    if (e == 0) f = s;                                       // zero (and subnormals: far below a millimetre)
    else if (e == 31) f = s | 0x7f800000u | (m << 13);
    else f = s | ((e + 112u) << 23) | (m << 13);
    float out;
    memcpy(&out, &f, 4);
    return out;
}

static void UploadMaterials(UINT64 uvBytes, UINT64 colBytes);

// A wind tree's vertices, 16 floats each (normal.xyz, colour alpha; uv0; uv1.xyz, its kind; uv2), from its position
// stream (vb: its first vertex; vbBytes: what was read); each vertex's kind from the listed submeshes that use it (0 branch,
// 1 frond, 2 leaf). d: its RtSetWindMeshes entry.
static void WindAttributes(const MeshDesc& md, const int* d, const std::vector<int>& kinds, const std::vector<SubDesc>& subs,
    const BYTE* vb, UINT64 vbBytes, const BYTE* ib, bool idx16, UINT64 iCount, float* out)
{
    if ((UINT64)md.vertexCount * (UINT64)md.stride > vbBytes) return;
    auto read = [&](const BYTE* v, int off, int fmt, int dim, float* o, int want)
    {
        static const int size[7] = { 0, 4, 2, 1, 2, 1, 2 };
        if (fmt <= 0 || fmt > 6 || dim <= 0 || off < 0 || off + size[fmt] * dim > md.stride) return;
        v += off;
        for (int c = 0; c < dim && c < want; c++)
        {
            switch (fmt)
            {
            case 1: memcpy(&o[c], v + 4 * c, 4); break;
            case 2: { UINT16 h; memcpy(&h, v + 2 * c, 2); o[c] = Half(h); break; }
            case 3: o[c] = v[c] / 255.0f; break;
            case 4: { UINT16 h; memcpy(&h, v + 2 * c, 2); o[c] = h / 65535.0f; break; }
            case 5: { float f = (INT8)v[c] / 127.0f; o[c] = f < -1.0f ? -1.0f : f; break; }
            case 6: { INT16 h; memcpy(&h, v + 2 * c, 2); float f = h / 32767.0f; o[c] = f < -1.0f ? -1.0f : f; break; }
            }
        }
    };
    const BYTE* v = vb;
    for (int i = 0; i < md.vertexCount; i++, v += md.stride)
    {
        float* o = out + (size_t)i * 16;
        read(v, d[1], d[2], d[3], o, 3);
        float col[4] = { 1.0f, 1.0f, 1.0f, 1.0f };   // (no colours: not a facing leaf, which is alpha 0)
        read(v, d[13], d[14], d[15], col, 4);
        o[3] = col[3];
        read(v, d[4], d[5], d[6], o + 4, 4);
        read(v, d[7], d[8], d[9], o + 8, 3);
        read(v, d[10], d[11], d[12], o + 12, 4);
    }
    for (int s = 0; s < md.subCount; s++)
    {
        int k = d[16] >= 0 && d[16] + s < (int)kinds.size() ? kinds[d[16] + s] : 0;
        if (k <= 0 || md.firstSub + s >= (int)subs.size()) continue;
        const SubDesc& sd = subs[md.firstSub + s];
        if (sd.indexStart < 0 || sd.indexCount <= 0 || (UINT64)sd.indexStart + (UINT64)sd.indexCount > iCount) continue;
        for (int j = 0; j < sd.indexCount; j++)
        {
            UINT64 at = (UINT64)sd.indexStart + (UINT64)j;
            UINT32 ix;
            if (idx16) { UINT16 h; memcpy(&h, ib + at * 2, 2); ix = h; }
            else memcpy(&ix, ib + at * 4, 4);
            INT64 vi = (INT64)ix + sd.baseVertex;
            if (vi < 0 || vi >= md.vertexCount) continue;
            float& kind = out[(size_t)vi * 16 + 11];
            if ((float)k > kind) kind = (float)k;
        }
    }
}

static void BuildScene()
{
    double t0 = NowMs();
    std::vector<MeshDesc> meshes;
    std::vector<SubDesc> subs;
    std::vector<int> instMesh;
    std::vector<float> instMat;
    std::vector<int> instFlags;
    std::vector<int> varMesh, varFirst, varTiles, instVar;
    std::vector<int> windDesc, windKinds;
    {
        std::lock_guard<std::mutex> l(gSceneMutex);
        meshes.swap(gMeshIn);
        subs.swap(gSubIn);
        instMesh.swap(gInstMeshIn);
        instMat.swap(gInstMatIn);
        instFlags.swap(gInstFlagsIn);
        varMesh.swap(gVarMeshIn);
        varFirst.swap(gVarFirstIn);
        varTiles.swap(gVarTilesIn);
        instVar.swap(gInstVarIn);
        windDesc.swap(gWindDescIn);
        windKinds.swap(gWindKindsIn);
    }
    if (meshes.empty()) { Log("[TraceSixRT] no meshes handed over: nothing to build"); return; }
    ID3D11Resource* any = nullptr;
    for (const MeshDesc& md : meshes) if (md.vb) { any = (ID3D11Resource*)md.vb; break; }
    if (!EnsureDevices(any)) return;
    if (!WaitIdle()) return;
    DropScene();
    const double mb = 1.0 / 1048576.0;
    gCornersMended = gPartsOut = 0;
    double vramBefore = 0.0, vramBudget = 0.0, vramSys = 0.0;
    bool vramRead = VramNow(vramBefore, vramBudget, vramSys);

    //--- 1. where each mesh goes in one position buffer (float3) and one index buffer (uint32) -----------
    // Less video memory, nothing left out: a mesh whose own indices are 16-bit keeps them 16-bit (its region in
    // gIdx 4-byte aligned, the row's flag 4); texture coordinates are stored only for meshes with a material tile (in their
    // first use or a variant), colours only for those of them that have a colour stream - the trace reads neither for the rest.
    const size_t n = meshes.size();
    std::vector<UINT64> vBase(n, 0), iBase(n, 0), iCount(n, 0), iByte(n, 0), iLenB(n, 0), uBase(n, 0), cBase(n, 0);
    std::vector<UINT> vBytes(n, 0), iBytes(n, 0), uBytes(n, 0), cBytes(n, 0);   // (uBytes / cBytes: a texture coordinate / colour stream of its own, else 0)
    std::vector<char> ok(n, 0), idx16(n, 0), needUV(n, 0), needCol(n, 0), hasTile(n, 0);
    UINT64 totalV = 0, totalI = 0, totalIB = 0, totalU = 0, totalC = 0;
    int skipped = 0;
    for (size_t m = 0; m < n; m++)
        for (int s = 0; s < meshes[m].subCount; s++)
            if (meshes[m].firstSub + s < (int)subs.size() && subs[meshes[m].firstSub + s].tile >= 0) { hasTile[m] = 1; break; }
    for (size_t v = 0; v < varMesh.size() && v < varFirst.size(); v++)
    {
        int m = varMesh[v];
        if (m < 0 || m >= (int)n) continue;
        for (int s = 0; s < meshes[m].subCount; s++)
        {
            size_t at = (size_t)varFirst[v] + (size_t)s;
            if (at < varTiles.size() && varTiles[at] >= 0) { hasTile[m] = 1; break; }
        }
    }
    for (size_t m = 0; m < n; m++)
    {
        MeshDesc& md = meshes[m];
        if (!md.vb || !md.ib || md.vertexCount <= 0 || md.stride <= 0) { skipped++; continue; }
        D3D11_BUFFER_DESC vd = {}, id = {};
        ((ID3D11Buffer*)md.vb)->GetDesc(&vd);
        ((ID3D11Buffer*)md.ib)->GetDesc(&id);
        UINT64 posSize = md.posFormat == 0 ? 12 : 6;
        if ((UINT64)md.posOffset + ((UINT64)md.vertexCount - 1) * (UINT64)md.stride + posSize > vd.ByteWidth) { skipped++; continue; }
        // its texture coordinates, where they can be read (else none: the voxels' colour)
        if (md.uvFormat > 0 && md.uvVb && md.uvStride > 0)
        {
            D3D11_BUFFER_DESC ud = vd;
            if (md.uvVb != md.vb) ((ID3D11Buffer*)md.uvVb)->GetDesc(&ud);
            UINT64 uvSize = md.uvFormat == 1 ? 8 : 4;
            if ((UINT64)md.uvOffset + ((UINT64)md.vertexCount - 1) * (UINT64)md.uvStride + uvSize > ud.ByteWidth) md.uvFormat = 0;
            else if (md.uvVb != md.vb) uBytes[m] = ud.ByteWidth;
        }
        else md.uvFormat = 0;
        // its colours (the painted materials' layer weights), where they can be read
        if (md.colFormat > 0 && md.colVb && md.colStride > 0)
        {
            D3D11_BUFFER_DESC cd = vd;
            if (md.colVb != md.vb) ((ID3D11Buffer*)md.colVb)->GetDesc(&cd);
            UINT64 colSize = md.colFormat == 1 ? 4 : md.colFormat == 2 ? 16 : 8;
            if ((UINT64)md.colOffset + ((UINT64)md.vertexCount - 1) * (UINT64)md.colStride + colSize > cd.ByteWidth) md.colFormat = 0;
            else if (md.colVb != md.vb && md.colVb != md.uvVb) cBytes[m] = cd.ByteWidth;
            else if (md.colVb != md.vb && md.colVb == md.uvVb && uBytes[m] == 0) md.colFormat = 0;   // (the texture coordinates' stream, not staged: none)
        }
        else md.colFormat = 0;
        vBytes[m] = vd.ByteWidth;
        iBytes[m] = id.ByteWidth;
        iCount[m] = md.index32 ? id.ByteWidth / 4 : id.ByteWidth / 2;
        vBase[m] = totalV;
        iBase[m] = totalI;
        totalV += (UINT64)md.vertexCount;
        totalI += iCount[m];
        idx16[m] = md.index32 ? 0 : 1;
        iByte[m] = totalIB;
        iLenB[m] = ((idx16[m] ? iCount[m] * 2 : iCount[m] * 4) + 3) & ~3ull;
        totalIB += iLenB[m];
        needUV[m] = md.uvFormat > 0 && hasTile[m] ? 1 : 0;
        needCol[m] = md.colFormat > 0 && needUV[m] ? 1 : 0;
        uBase[m] = totalU;
        cBase[m] = totalC;
        if (needUV[m]) totalU += (UINT64)md.vertexCount;
        if (needCol[m]) totalC += (UINT64)md.vertexCount;
        ok[m] = 1;
    }
    // the wind trees' meshes: where their vertices go in gWindAttr (4 float4 each)
    std::vector<int> windOf(n, -1);   // its entry in windDesc
    std::vector<UINT64> aBase(n, 0);
    UINT64 totalA = 0;
    for (size_t e = 0; e + kWindDesc <= windDesc.size(); e += kWindDesc)
    {
        int m = windDesc[e];
        if (m < 0 || m >= (int)n || !ok[m] || windOf[m] >= 0) continue;
        windOf[m] = (int)e;
        aBase[m] = totalA;
        totalA += (UINT64)meshes[m].vertexCount;
    }
    std::vector<float> windCpu((size_t)totalA * 16, 0.0f);
    // (gIdx padded: TriIdx reads 8 bytes from the 4-byte boundary at or before a 16-bit triangle)
    UINT64 posBytes = totalV * 12, idxBytes = totalIB + 16, uvBytes = totalU * 8, colBytes = totalC * 4;
    gPos = MakeBuffer(posBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    gIdx = MakeBuffer(idxBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    gUV = MakeBuffer(uvBytes > 0 ? uvBytes : 8, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    gCol = MakeBuffer(colBytes > 0 ? colBytes : 4, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    if (!gPos || !gIdx || !gUV || !gCol) { Log("[TraceSixRT] geometry buffers failed (%.0f MB + %.0f MB + %.0f MB)", posBytes * mb, idxBytes * mb, uvBytes * mb); gStatus = RT_BUILD_FAILED; DropScene(); return; }

    //--- 2. the game's buffers read back a batch at a time, converted and sent on ------------------------
    // D3D11: a batch of meshes' vertex + index buffers into one staging buffer, one Map. Converted from there
    // straight into a D3D12 upload buffer (positions to float3, indices to uint32: at most twice the size)
    // and copied into place. Nothing of the whole map is held in system memory at once.
    const UINT kStage = 128u << 20;
    const UINT64 kUp = 256ull << 20;
    ComPtr<ID3D11Buffer> stage;
    {
        D3D11_BUFFER_DESC bd = {};
        bd.ByteWidth = kStage;
        bd.Usage = D3D11_USAGE_STAGING;
        bd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        if (FAILED(g11->CreateBuffer(&bd, nullptr, &stage))) { Log("[TraceSixRT] staging buffer failed"); gStatus = RT_BUILD_FAILED; DropScene(); return; }
    }
    ComPtr<ID3D12Resource> up = MakeBuffer(kUp, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    BYTE* upMem = nullptr;
    if (!up || FAILED(up->Map(0, nullptr, (void**)&upMem))) { gStatus = RT_BUILD_FAILED; DropScene(); return; }
    UINT64 bytesRead = 0;
    int batches = 0;
    double tWait = 0.0;
    size_t next = 0;
    while (next < n)
    {
        struct Slot { size_t mesh; UINT vOff, iOff, uOff, cOff; };
        std::vector<Slot> slots;
        UINT used = 0;
        UINT64 vFirst = 0, vEnd = 0, iFirst = 0, iEnd = 0;
        UINT64 ibFirst = 0, ibEnd = 0, uFirst = 0, uEnd = 0, cFirst = 0, cEnd = 0;   // the compacted ranges
        size_t m = next;
        for (; m < n; m++)
        {
            if (!ok[m]) continue;
            UINT vAl = (vBytes[m] + 15) & ~15u, iAl = (iBytes[m] + 15) & ~15u, uAl = (uBytes[m] + 15) & ~15u, cAl = (cBytes[m] + 15) & ~15u;
            UINT64 conv = (UINT64)meshes[m].vertexCount * 24 + iCount[m] * 4;
            if ((UINT64)vAl + iAl + uAl + cAl > kStage || conv > kUp) { ok[m] = 0; skipped++; continue; }   // (no mesh is this big)
            if (slots.empty()) { vFirst = vBase[m]; iFirst = iBase[m]; ibFirst = iByte[m]; uFirst = uBase[m]; cFirst = cBase[m]; }
            UINT64 vNext = vBase[m] + meshes[m].vertexCount, iNext = iBase[m] + iCount[m];
            if (!slots.empty() && (used + vAl + iAl + uAl + cAl > kStage || (vNext - vFirst) * 24 + (iNext - iFirst) * 4 > kUp)) break;
            Slot s = { m, used, used + vAl, used + vAl + iAl, used + vAl + iAl + uAl };
            D3D11_BOX vb = { 0, 0, 0, vBytes[m], 1, 1 }, ib = { 0, 0, 0, iBytes[m], 1, 1 };
            gCtx11->CopySubresourceRegion(stage.Get(), 0, s.vOff, 0, 0, (ID3D11Buffer*)meshes[m].vb, 0, &vb);
            gCtx11->CopySubresourceRegion(stage.Get(), 0, s.iOff, 0, 0, (ID3D11Buffer*)meshes[m].ib, 0, &ib);
            if (uBytes[m] > 0)
            {
                D3D11_BOX ub = { 0, 0, 0, uBytes[m], 1, 1 };
                gCtx11->CopySubresourceRegion(stage.Get(), 0, s.uOff, 0, 0, (ID3D11Buffer*)meshes[m].uvVb, 0, &ub);
            }
            if (cBytes[m] > 0)
            {
                D3D11_BOX cb = { 0, 0, 0, cBytes[m], 1, 1 };
                gCtx11->CopySubresourceRegion(stage.Get(), 0, s.cOff, 0, 0, (ID3D11Buffer*)meshes[m].colVb, 0, &cb);
            }
            used += vAl + iAl + uAl + cAl;
            vEnd = vNext;
            iEnd = iNext;
            ibEnd = iByte[m] + iLenB[m];
            uEnd = uBase[m] + (needUV[m] ? (UINT64)meshes[m].vertexCount : 0);
            cEnd = cBase[m] + (needCol[m] ? (UINT64)meshes[m].vertexCount : 0);
            slots.push_back(s);
        }
        next = m;
        if (slots.empty()) continue;
        batches++;
        double w0 = NowMs();
        D3D11_MAPPED_SUBRESOURCE ms = {};
        if (FAILED(gCtx11->Map(stage.Get(), 0, D3D11_MAP_READ, 0, &ms))) { Log("[TraceSixRT] staging map failed"); gStatus = RT_BUILD_FAILED; DropScene(); return; }
        tWait += NowMs() - w0;
        const BYTE* base = (const BYTE*)ms.pData;
        // in the upload buffer: positions, indices (compacted bytes), texture coordinates, colours (compacted) -
        // within the bound checked above (24 bytes a vertex, 4 an index), which the compacted sizes never exceed
        const UINT64 posLen = (vEnd - vFirst) * 12, idxLen = ibEnd - ibFirst, uvLen = (uEnd - uFirst) * 8, colLen = (cEnd - cFirst) * 4;
        float* posOut = (float*)upMem;
        BYTE* idxOut = upMem + posLen;
        float* uvOut = (float*)(upMem + posLen + idxLen);
        UINT32* colOut = (UINT32*)(upMem + posLen + idxLen + uvLen);
        for (const Slot& s : slots)
        {
            const MeshDesc& md = meshes[s.mesh];
            float* p = posOut + (vBase[s.mesh] - vFirst) * 3;
            const BYTE* v = base + s.vOff + md.posOffset;
            // (checked before it is written: reading from an upload buffer costs 0.1 us a number, seconds for a map)
            float at[3], last[3] = { 0.0f, 0.0f, 0.0f };
            for (int i = 0; i < md.vertexCount; i++, v += md.stride, p += 3)
            {
                if (md.posFormat == 0) memcpy(at, v, 12);
                else
                {
                    UINT16 hv[3];
                    memcpy(hv, v, 6);
                    at[0] = Half(hv[0]); at[1] = Half(hv[1]); at[2] = Half(hv[2]);
                }
                if (!Finite(at[0]) || !Finite(at[1]) || !Finite(at[2]))   // (onto the corner before it: its triangles come to nothing or stay near)
                {
                    memcpy(at, last, 12);
                    gCornersMended++;
                }
                memcpy(p, at, 12);
                memcpy(last, at, 12);
            }
            // texture coordinates (0, 0 without them)
            float* u = uvOut + (uBase[s.mesh] - uFirst) * 2;   // (only meshes that need them)
            const BYTE* uv = base + (uBytes[s.mesh] > 0 ? s.uOff : s.vOff) + md.uvOffset;
            int us = md.uvStride > 0 ? md.uvStride : md.stride;
            for (int i = 0; needUV[s.mesh] && i < md.vertexCount; i++, uv += us, u += 2)
            {
                if (md.uvFormat == 1) memcpy(u, uv, 8);
                else if (md.uvFormat == 2) { UINT16 hv[2]; memcpy(hv, uv, 4); u[0] = Half(hv[0]); u[1] = Half(hv[1]); }
                else if (md.uvFormat == 3) { UINT16 hv[2]; memcpy(hv, uv, 4); u[0] = hv[0] / 65535.0f; u[1] = hv[1] / 65535.0f; }
                else { u[0] = 0.0f; u[1] = 0.0f; }
            }
            // colours, as RGBA8 (white without them)
            UINT32* cp = colOut + (cBase[s.mesh] - cFirst);   // (only meshes that need them)
            const BYTE* cv = base + (cBytes[s.mesh] > 0 ? s.cOff : md.colVb == md.vb ? s.vOff : s.uOff) + md.colOffset;
            auto pack = [](float r, float g, float b, float a) -> UINT32
            {
                auto q = [](float x) -> UINT32 { x = x < 0.0f ? 0.0f : x > 1.0f ? 1.0f : x; return (UINT32)(x * 255.0f + 0.5f); };
                return q(r) | (q(g) << 8) | (q(b) << 16) | (q(a) << 24);
            };
            for (int i = 0; needCol[s.mesh] && i < md.vertexCount; i++, cv += md.colStride, cp++)
            {
                if (md.colFormat == 1) memcpy(cp, cv, 4);
                else if (md.colFormat == 2) { float f4[4]; memcpy(f4, cv, 16); *cp = pack(f4[0], f4[1], f4[2], f4[3]); }
                else if (md.colFormat == 3) { UINT16 h4[4]; memcpy(h4, cv, 8); *cp = pack(Half(h4[0]), Half(h4[1]), Half(h4[2]), Half(h4[3])); }
                else if (md.colFormat == 4) { UINT16 h4[4]; memcpy(h4, cv, 8); *cp = pack(h4[0] / 65535.0f, h4[1] / 65535.0f, h4[2] / 65535.0f, h4[3] / 65535.0f); }
                else *cp = 0xffffffffu;
            }
            if (windOf[s.mesh] >= 0)
                WindAttributes(md, windDesc.data() + windOf[s.mesh], windKinds, subs, base + s.vOff, vBytes[s.mesh], base + s.iOff,
                    idx16[s.mesh] != 0, iCount[s.mesh], windCpu.data() + aBase[s.mesh] * 16);
            // indices as the mesh has them (16-bit ones stay 16-bit), the region padded to 4 bytes with zeros
            BYTE* q = idxOut + (iByte[s.mesh] - ibFirst);
            const BYTE* ip = base + s.iOff;
            // (every index inside the corners: a build reading past them is undefined; a part with one is left out)
            for (int k = 0; k < md.subCount; k++)
            {
                SubDesc& sd = subs[md.firstSub + k];
                if (sd.indexCount < 3 || sd.baseVertex < 0 || sd.indexStart < 0 || (UINT64)sd.indexStart + (UINT64)sd.indexCount > iCount[s.mesh]) continue;
                UINT32 hi = 0;
                if (idx16[s.mesh]) { const UINT16* x = (const UINT16*)ip + sd.indexStart; for (int j = 0; j < sd.indexCount; j++) hi = x[j] > hi ? x[j] : hi; }
                else { const UINT32* x = (const UINT32*)ip + sd.indexStart; for (int j = 0; j < sd.indexCount; j++) hi = x[j] > hi ? x[j] : hi; }
                if ((UINT64)hi + (UINT64)sd.baseVertex >= (UINT64)md.vertexCount) { sd.indexCount = 0; gPartsOut++; }
            }
            size_t iLen = (size_t)iCount[s.mesh] * (idx16[s.mesh] ? 2 : 4);
            memcpy(q, ip, iLen);
            if ((size_t)iLenB[s.mesh] > iLen) memset(q + iLen, 0, (size_t)iLenB[s.mesh] - iLen);
            bytesRead += vBytes[s.mesh] + iBytes[s.mesh];
        }
        gCtx11->Unmap(stage.Get(), 0);
        BeginBuildList();
        gBuildList->CopyBufferRegion(gPos.Get(), vFirst * 12, up.Get(), 0, (vEnd - vFirst) * 12);
        if (idxLen > 0) gBuildList->CopyBufferRegion(gIdx.Get(), ibFirst, up.Get(), posLen, idxLen);
        if (uvLen > 0) gBuildList->CopyBufferRegion(gUV.Get(), uFirst * 8, up.Get(), posLen + idxLen, uvLen);
        if (colLen > 0) gBuildList->CopyBufferRegion(gCol.Get(), cFirst * 4, up.Get(), posLen + idxLen + uvLen, colLen);
        if (!SubmitBuildListAndWait()) return;
    }
    up->Unmap(0, nullptr);
    up.Reset();
    stage.Reset();
    {
        BeginBuildList();
        D3D12_RESOURCE_BARRIER b[4];
        Transition(gPos.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[0]);
        Transition(gIdx.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[1]);
        Transition(gUV.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[2]);
        Transition(gCol.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[3]);
        gBuildList->ResourceBarrier(4, b);
        if (!SubmitBuildListAndWait()) return;
    }
    // the wind trees' vertices
    if (totalA > 0)
    {
        UINT64 bytes = totalA * 64;
        gWindAttr = MakeBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        ComPtr<ID3D12Resource> wup = gWindAttr ? MakeBuffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ) : nullptr;
        BYTE* wp = nullptr;
        if (wup && SUCCEEDED(wup->Map(0, nullptr, (void**)&wp)))
        {
            memcpy(wp, windCpu.data(), (size_t)bytes);
            wup->Unmap(0, nullptr);
            BeginBuildList();
            gBuildList->CopyBufferRegion(gWindAttr.Get(), 0, wup.Get(), 0, bytes);
            D3D12_RESOURCE_BARRIER wb;
            Transition(gWindAttr.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, wb);
            gBuildList->ResourceBarrier(1, &wb);
            if (!SubmitBuildListAndWait()) return;
            Name(gWindAttr.Get(), L"TraceSix wind trees' vertices");
        }
        else gWindAttr.Reset();
        if (!gWindAttr) Log("[TraceSixRT] Tree wind: the trees' vertices could not be stored (%.0f MB): their leaves keep still in the rays.", bytes * mb);
    }
    std::vector<float>().swap(windCpu);
    double tRead = NowMs();
    double vGeo = 0.0, vBlas = 0.0, vTlas = 0.0, vIgnB = 0.0, vIgnS = 0.0;   // video memory after each stage
    if (vramRead) VramNow(vGeo, vIgnB, vIgnS);

    //--- 3. a bottom-level structure per mesh (a geometry per solid submesh) ------------------------------
    std::vector<std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>> geos(n);
    std::vector<UINT64> preSize(n, 0);
    UINT64 scratchMax = 0, tris = 0;
    D3D12_GPU_VIRTUAL_ADDRESS posVA = gPos->GetGPUVirtualAddress(), idxVA = gIdx->GetGPUVirtualAddress();
    const D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS blasFlags =
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE | D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_ALLOW_COMPACTION;
    // (MINIMIZE_MEMORY saves under 1% on Streets with an AMD driver: not worth any trace cost)
    int built = 0, cutouts = 0;
    // The geometry table: one row per geometry, in BLAS order (first index, first vertex, material tile, flags). An
    // instance's InstanceID is its mesh's first row, so a hit's row is InstanceID + GeometryIndex.
    // 8 values a row: the first index is a byte offset into gIdx, flag 4 = 16-bit indices; then the first texture
    // coordinate and the first colour (0xffffffff: none stored), and two unused.
    const UINT32 kNone = 0xffffffffu;
    std::vector<UINT32> rows;
    std::vector<UINT32> firstRow(n, 0);
    std::vector<std::vector<int>> rowOfSub(n);   // each listed submesh's row (-1: not built), for the variants
    std::vector<char> oneSided(n, 0);   // terrain: met from above only (see the instances)
    for (size_t m = 0; m < n; m++)
    {
        if (!ok[m]) continue;
        const MeshDesc& md = meshes[m];
        UINT64 meshTris = 0;
        firstRow[m] = (UINT32)(rows.size() / 8);
        rowOfSub[m].assign(md.subCount > 0 ? md.subCount : 0, -1);
        for (int s = 0; s < md.subCount; s++)
        {
            const SubDesc& sd = subs[md.firstSub + s];
            if (sd.indexCount < 3 || sd.baseVertex < 0 || sd.baseVertex >= md.vertexCount || sd.indexStart < 0
                || (UINT64)sd.indexStart + (UINT64)sd.indexCount > iCount[m]) continue;
            rowOfSub[m][s] = (int)(rows.size() / 8);
            D3D12_RAYTRACING_GEOMETRY_DESC g = {};
            g.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
            // alpha-tested: not opaque, so the trace sees each hit and lets it count by chance (Cover)
            // see-through (alpha-tested, glass): each triangle reported once per ray (glass multiplies its colour in)
            g.Flags = (sd.flags & 1) ? D3D12_RAYTRACING_GEOMETRY_FLAG_NO_DUPLICATE_ANYHIT_INVOCATION : D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
            if (sd.flags & 1) cutouts++;
            if (sd.flags & 2) oneSided[m] = 1;
            const UINT64 isz = idx16[m] ? 2 : 4;
            rows.push_back((UINT32)(iByte[m] + (UINT64)sd.indexStart * isz));
            rows.push_back((UINT32)(vBase[m] + (UINT64)sd.baseVertex));
            rows.push_back(md.uvFormat > 0 && sd.tile >= 0 ? (UINT32)sd.tile : 0xffffffffu);   // (no texture coordinates: no tile)
            rows.push_back((UINT32)sd.flags | (idx16[m] ? 4u : 0u));
            rows.push_back(needUV[m] ? (UINT32)(uBase[m] + (UINT64)sd.baseVertex) : kNone);
            rows.push_back(needCol[m] ? (UINT32)(cBase[m] + (UINT64)sd.baseVertex) : kNone);
            rows.push_back(0u);
            rows.push_back(0u);
            g.Triangles.VertexBuffer.StartAddress = posVA + (vBase[m] + (UINT64)sd.baseVertex) * 12;
            g.Triangles.VertexBuffer.StrideInBytes = 12;
            g.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
            g.Triangles.VertexCount = (UINT)(md.vertexCount - sd.baseVertex);
            g.Triangles.IndexBuffer = idxVA + iByte[m] + (UINT64)sd.indexStart * isz;
            g.Triangles.IndexFormat = idx16[m] ? DXGI_FORMAT_R16_UINT : DXGI_FORMAT_R32_UINT;
            g.Triangles.IndexCount = (UINT)(sd.indexCount / 3 * 3);
            geos[m].push_back(g);
            meshTris += sd.indexCount / 3;
        }
        if (geos[m].empty()) continue;
        tris += meshTris;
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = {};
        in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
        in.Flags = blasFlags;
        in.NumDescs = (UINT)geos[m].size();
        in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
        in.pGeometryDescs = geos[m].data();
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
        g12->GetRaytracingAccelerationStructurePrebuildInfo(&in, &pre);
        preSize[m] = (pre.ResultDataMaxSizeInBytes + 255) & ~255ull;
        if (pre.ScratchDataSizeInBytes > scratchMax) scratchMax = pre.ScratchDataSizeInBytes;
        built++;
    }
    if (built == 0) { Log("[TraceSixRT] none of the %d meshes had triangles that could be read", (int)n); gStatus = RT_BUILD_FAILED; DropScene(); return; }
    // the material variants' rows: their mesh's rows, each with the variant's own tile
    std::vector<UINT32> varRow(varMesh.size(), 0xffffffffu);
    for (size_t v = 0; v < varMesh.size(); v++)
    {
        int m = varMesh[v];
        if (m < 0 || m >= (int)n || geos[m].empty() || v >= varFirst.size()) continue;
        const MeshDesc& md = meshes[m];
        UINT32 start = (UINT32)(rows.size() / 8);
        bool any = false;
        for (int s = 0; s < md.subCount && s < (int)rowOfSub[m].size(); s++)
        {
            int r = rowOfSub[m][s];
            if (r < 0) continue;
            int t = varFirst[v] + s < (int)varTiles.size() ? varTiles[varFirst[v] + s] : -1;
            UINT32 rr[8];   // (copied first: push_back may move rows)
            for (int j = 0; j < 8; j++) rr[j] = rows[(size_t)r * 8 + j];
            rr[2] = md.uvFormat > 0 && t >= 0 ? (UINT32)t : 0xffffffffu;
            for (int j = 0; j < 8; j++) rows.push_back(rr[j]);
            any = true;
        }
        if (any) varRow[v] = start;
    }
    if (rows.size() / 8 >= (1u << 24)) { Log("[TraceSixRT] %d geometries: more than an instance id can name", (int)(rows.size() / 8)); gStatus = RT_BUILD_FAILED; DropScene(); return; }
    {
        UINT64 bytes = rows.size() * 4;
        gGeoBuf = MakeBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        ComPtr<ID3D12Resource> up = MakeBuffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* p = nullptr;
        if (!gGeoBuf || !up || FAILED(up->Map(0, nullptr, &p))) { gStatus = RT_BUILD_FAILED; DropScene(); return; }
        memcpy(p, rows.data(), (size_t)bytes);
        up->Unmap(0, nullptr);
        BeginBuildList();
        gBuildList->CopyBufferRegion(gGeoBuf.Get(), 0, up.Get(), 0, bytes);
        D3D12_RESOURCE_BARRIER b;
        Transition(gGeoBuf.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b);
        gBuildList->ResourceBarrier(1, &b);
        if (!SubmitBuildListAndWait()) return;
    }

    // Built in batches of up to kBatch bytes and compacted batch by batch into buffers of their own, so the
    // uncompacted structures of the whole map never sit in video memory at once. Within a batch several builds
    // run at once, each with its own slice of scratch (up to kScratch in all).
    //   kBatch is small: a batch is ONE submission to the GPU, and one that runs past ~2 s is a driver reset (TDR).
    // 512 MB of structures is a fraction of a second on a fast card, not on a slower or memory-starved one.
    const UINT64 kBatch = 64ull << 20, kScratch = 256ull << 20;
    UINT64 slice = (scratchMax + 255) & ~255ull;
    int par = (int)(kScratch / slice);
    if (par < 1) par = 1;
    if (par > 16) par = 16;
    ComPtr<ID3D12Resource> scratch = MakeBuffer(slice * par, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    if (!scratch) { Log("[TraceSixRT] scratch memory failed (%.0f MB)", slice * par * mb); gStatus = RT_BUILD_FAILED; DropScene(); return; }
    std::vector<D3D12_GPU_VIRTUAL_ADDRESS> blasAddr(n, 0);
    UINT64 poolTotal = 0, compactTotal = 0, peakPool = 0;
    double tBuild = 0.0, tCompact = 0.0;
    size_t bStart = 0;
    while (bStart < n)
    {
        double b0 = NowMs();
        std::vector<size_t> batch;
        UINT64 poolSize = 0;
        size_t m = bStart;
        for (; m < n; m++)
        {
            if (geos[m].empty()) continue;
            if (!batch.empty() && poolSize + preSize[m] > kBatch) break;
            batch.push_back(m);
            poolSize += preSize[m];
        }
        bStart = m;
        if (batch.empty()) continue;
        int count = (int)batch.size();
        ComPtr<ID3D12Resource> pool = MakeBuffer(poolSize, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        ComPtr<ID3D12Resource> sizes = MakeBuffer(8ull * count, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        ComPtr<ID3D12Resource> sizesRead = MakeBuffer(8ull * count, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
        if (!pool || !sizes || !sizesRead) { Log("[TraceSixRT] memory for a batch of structures failed (%.0f MB)", poolSize * mb); gStatus = RT_BUILD_FAILED; DropScene(); return; }
        if (poolSize > peakPool) peakPool = poolSize;
        std::vector<UINT64> off(count, 0);
        BeginBuildList();
        UINT64 o = 0;
        for (int k = 0; k < count; k++)
        {
            size_t mi = batch[k];
            off[k] = o;
            o += preSize[mi];
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC bd = {};
            bd.Inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
            bd.Inputs.Flags = blasFlags;
            bd.Inputs.NumDescs = (UINT)geos[mi].size();
            bd.Inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
            bd.Inputs.pGeometryDescs = geos[mi].data();
            bd.DestAccelerationStructureData = pool->GetGPUVirtualAddress() + off[k];
            bd.ScratchAccelerationStructureData = scratch->GetGPUVirtualAddress() + slice * (k % par);
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_DESC pi = {};
            pi.InfoType = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_POSTBUILD_INFO_COMPACTED_SIZE;
            pi.DestBuffer = sizes->GetGPUVirtualAddress() + 8ull * k;
            gBuildList->BuildRaytracingAccelerationStructure(&bd, 1, &pi);
            if ((k + 1) % par == 0) UavBarrier(gBuildList.Get(), scratch.Get());   // before the slices are used again
            if ((k + 1) % 4096 == 0) { if (!SubmitBuildListAndWait()) return; BeginBuildList(); }
        }
        UavBarrier(gBuildList.Get(), pool.Get());
        UavBarrier(gBuildList.Get(), scratch.Get());
        {
            D3D12_RESOURCE_BARRIER b;
            Transition(sizes.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE, b);
            gBuildList->ResourceBarrier(1, &b);
            gBuildList->CopyBufferRegion(sizesRead.Get(), 0, sizes.Get(), 0, 8ull * count);
        }
        if (!SubmitBuildListAndWait()) return;
        double b1 = NowMs();
        tBuild += b1 - b0;

        // compaction: each structure copied into just the room it needs, into this batch's own buffer
        std::vector<UINT64> csize(count, 0);
        {
            UINT64* p = nullptr;
            D3D12_RANGE rr = { 0, (SIZE_T)(8ull * count) };
            if (FAILED(sizesRead->Map(0, &rr, (void**)&p))) { gStatus = RT_BUILD_FAILED; DropScene(); return; }
            memcpy(csize.data(), p, 8ull * count);
            D3D12_RANGE none = { 0, 0 };
            sizesRead->Unmap(0, &none);
        }
        UINT64 cTotal = 0;
        std::vector<UINT64> coff(count, 0);
        for (int k = 0; k < count; k++) { coff[k] = cTotal; cTotal += (csize[k] + 255) & ~255ull; }
        ComPtr<ID3D12Resource> dst = cTotal > 0 && cTotal < poolSize
            ? MakeBuffer(cTotal, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS)
            : nullptr;
        if (dst)
        {
            BeginBuildList();
            for (int k = 0; k < count; k++)
            {
                D3D12_GPU_VIRTUAL_ADDRESS to = dst->GetGPUVirtualAddress() + coff[k];
                gBuildList->CopyRaytracingAccelerationStructure(to, pool->GetGPUVirtualAddress() + off[k], D3D12_RAYTRACING_ACCELERATION_STRUCTURE_COPY_MODE_COMPACT);
                blasAddr[batch[k]] = to;
            }
            UavBarrier(gBuildList.Get(), dst.Get());
            if (!SubmitBuildListAndWait()) return;
            gBlasPools.push_back(dst);
            compactTotal += cTotal;
        }
        else
        {
            // (no room for the compacted copy, or nothing to gain: the batch stays as built)
            for (int k = 0; k < count; k++) blasAddr[batch[k]] = pool->GetGPUVirtualAddress() + off[k];
            gBlasPools.push_back(pool);
            compactTotal += poolSize;
        }
        poolTotal += poolSize;
        tCompact += NowMs() - b1;
    }
    scratch.Reset();
    if (vramRead) VramNow(vBlas, vIgnB, vIgnS);
    double tBlas = NowMs();

    // the wind trees' meshes: their geometry and own bottom level, for the slots
    int windMeshes = 0;
    for (size_t m = 0; m < n && gWindAttr; m++)
    {
        if (windOf[m] < 0 || geos[m].empty() || !blasAddr[m]) continue;
        WindMesh& w = gWindMeshes[(int)m];
        w.vBase = vBase[m]; w.aByte = aBase[m] * 64; w.verts = (UINT)meshes[m].vertexCount; w.blas = blasAddr[m]; w.geos = geos[m];
        windMeshes++;
    }
    gInstMeshOf = instMesh;
    if (windMeshes > 0)
        Log("[TraceSixRT] Tree wind: %d swaying trees' meshes kept for the wind (%.1f MB of their vertices).", windMeshes, totalA * 64 * mb);
    //--- 4. the top level: one instance per placed mesh -------------------------------------------------
    std::vector<D3D12_RAYTRACING_INSTANCE_DESC> id;
    id.reserve(instMesh.size());
    gInstSlot.assign(instMesh.size(), -1);
    int shapesOut = 0;
    for (size_t i = 0; i < instMesh.size(); i++)
    {
        int m = instMesh[i];
        if (m < 0 || m >= (int)n || !blasAddr[m]) continue;
        if (!Placeable(&instMat[12 * i])) { gShapesOut++; shapesOut++; continue; }
        gInstSlot[i] = (int)id.size();
        D3D12_RAYTRACING_INSTANCE_DESC d = {};
        memcpy(d.Transform, &instMat[12 * i], sizeof(d.Transform));
        d.InstanceID = firstRow[m];   // the trace finds a hit's triangle through the geometry table from here
        // a copy placed with other materials: its variant's rows (same geometry, its own tiles)
        if (i < instVar.size() && instVar[i] >= 0 && instVar[i] < (int)varRow.size() && varRow[instVar[i]] != 0xffffffffu)
            d.InstanceID = varRow[instVar[i]];
        // A lamp's own fixture: mask 2, which lamp shadow rays leave out (a point light sits inside its bulb or
        // housing - a shadow ray to it would always be stopped by that); everything else, light and sun rays
        // included, sees every instance.
        // flag 2 = it keeps the game's own sun shadow in RayTracedWorld (alpha-tested): mask 4, which the sun's
        // rays leave out in that mode. flag 4 = such a tree: mask 8, which they take with "Ray-Traced Tree Shadows Up Close".
        int fl = i < instFlags.size() ? instFlags[i] : 0;
        d.InstanceMask = (fl & 1) ? 0x02 : (fl & 4) ? 0x08 : (fl & 2) ? 0x04 : 0x01;
        // flag 8 = it holds see-through glass: + mask 0x10, the only instances the sun's look for glass visits (GlassThrough)
        if (fl & 8) d.InstanceMask |= 0x10;
        // Two-sided, as Tarkov's single-sided roofs and walls must stop light from behind too - except the terrain.
        // The game draws it with level-of-detail patches a few centimetres off the heightmap these triangles are
        // made from, varying with where the camera is: rays starting on the drawn ground can start under this
        // one and hit its underside at once (black patches that moved with the player). A ray can only reach a
        // heightfield's underside from below it, so the trace culls back faces and the terrain alone takes part
        // (its triangles are clockwise seen from above: front facing, in DXR's left-handed default).
        d.Flags = oneSided[m] ? D3D12_RAYTRACING_INSTANCE_FLAG_NONE : D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_CULL_DISABLE;
        d.AccelerationStructure = blasAddr[m];
        id.push_back(d);
    }
    if (id.empty()) { Log("[TraceSixRT] no instances to place"); gStatus = RT_BUILD_FAILED; DropScene(); return; }
    if (shapesOut || gCornersMended || gPartsOut)
        Log("[TraceSixRT] Broken shapes kept out: %d placed with no size or broken numbers, %d corner(s) with broken numbers, %d part(s) naming corners their mesh has not.",
            shapesOut, gCornersMended, gPartsOut);
    std::vector<D3D12_RAYTRACING_INSTANCE_DESC> glassId;
    gGlassSlot.clear();
    for (size_t i = 0; i < id.size(); i++)
        if (id[i].InstanceMask & 0x10) { gGlassSlot[(int)i] = (int)glassId.size(); glassId.push_back(id[i]); }
    gInstBuf = MakeBuffer(id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    gInstDef = MakeBuffer(id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    if (!gInstBuf || !gInstDef) { gStatus = RT_BUILD_FAILED; DropScene(); return; }
    {
        void* p = nullptr;
        gInstBuf->Map(0, nullptr, &p);
        memcpy(p, id.data(), id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        gInstBuf->Unmap(0, nullptr);
    }
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS tin = {};
    tin.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
    tin.Flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
    tin.NumDescs = (UINT)id.size();
    tin.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    tin.InstanceDescs = gInstDef->GetGPUVirtualAddress();
    D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO tp = {};
    g12->GetRaytracingAccelerationStructurePrebuildInfo(&tin, &tp);
    gTlas = MakeBuffer(tp.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    gTlasAlt = MakeBuffer(tp.ResultDataMaxSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    gTlasUpd = MakeBuffer(tp.ScratchDataSizeInBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    gTlasIn = tin;
    if (!gTlas || !gTlasAlt || !gTlasUpd) { gStatus = RT_BUILD_FAILED; DropScene(); return; }
    // the glass's own top level (none in the map: an empty one, which every ray misses at once)
    const UINT64 glassBytes = std::max<size_t>(glassId.size(), 1) * sizeof(D3D12_RAYTRACING_INSTANCE_DESC);
    ComPtr<ID3D12Resource> glassUp = MakeBuffer(glassBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    gGlassDef = MakeBuffer(glassBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    if (glassUp && gGlassDef)
    {
        void* p = nullptr;
        glassUp->Map(0, nullptr, &p);
        if (!glassId.empty()) memcpy(p, glassId.data(), glassId.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
        glassUp->Unmap(0, nullptr);
        gGlassIn = tin;
        gGlassIn.NumDescs = (UINT)glassId.size();
        gGlassIn.InstanceDescs = gGlassDef->GetGPUVirtualAddress();
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO gp = {};
        g12->GetRaytracingAccelerationStructurePrebuildInfo(&gGlassIn, &gp);
        gGlassTlas = MakeBuffer(std::max<UINT64>(gp.ResultDataMaxSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        gGlassAlt = MakeBuffer(std::max<UINT64>(gp.ResultDataMaxSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
        gGlassUpd = MakeBuffer(std::max<UINT64>(gp.ScratchDataSizeInBytes, 256), D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
    }
    const bool glassOwn = gGlassTlas && gGlassAlt && gGlassUpd;
    if (!glassOwn) { gGlassTlas.Reset(); gGlassSlot.clear(); }   // (the looks for glass then go through the whole map's, by its mask)
    BeginBuildList();
    gBuildList->CopyBufferRegion(gInstDef.Get(), 0, gInstBuf.Get(), 0, id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
    {
        D3D12_RESOURCE_BARRIER ib;
        Transition(gInstDef.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, ib);
        gBuildList->ResourceBarrier(1, &ib);
    }
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC tb = {};
    tb.Inputs = tin;
    tb.DestAccelerationStructureData = gTlas->GetGPUVirtualAddress();
    tb.ScratchAccelerationStructureData = gTlasUpd->GetGPUVirtualAddress();
    gBuildList->BuildRaytracingAccelerationStructure(&tb, 0, nullptr);
    UavBarrier(gBuildList.Get(), gTlas.Get());
    if (glassOwn)
    {
        gBuildList->CopyBufferRegion(gGlassDef.Get(), 0, glassUp.Get(), 0, glassBytes);
        D3D12_RESOURCE_BARRIER ib;
        Transition(gGlassDef.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, ib);
        gBuildList->ResourceBarrier(1, &ib);
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC gb = {};
        gb.Inputs = gGlassIn;
        gb.DestAccelerationStructureData = gGlassTlas->GetGPUVirtualAddress();
        gb.ScratchAccelerationStructureData = gGlassUpd->GetGPUVirtualAddress();
        gBuildList->BuildRaytracingAccelerationStructure(&gb, 0, nullptr);
        UavBarrier(gBuildList.Get(), gGlassTlas.Get());
    }
    if (!SubmitBuildListAndWait()) return;
    double tTlas = NowMs();
    size_t instBytes = id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC);
    gInstBuf.Reset();   // (in gInstDef now)
    if (vramRead) VramNow(vTlas, vIgnB, vIgnS);

    gStats[0] = (float)n;
    gStats[1] = (float)built;
    gStats[2] = (float)id.size();
    gStats[3] = (float)tris;
    gStats[4] = (float)(posBytes * mb);
    gStats[5] = (float)(idxBytes * mb);
    gStats[6] = (float)(poolTotal * mb);
    gStats[7] = (float)(compactTotal * mb);
    gStats[8] = (float)(tp.ResultDataMaxSizeInBytes * mb);
    gStats[9] = (float)(tTlas - t0);
    Name(gPos.Get(), L"TraceSix positions");
    Name(gIdx.Get(), L"TraceSix indices");
    Name(gTlas.Get(), L"TraceSix top level");
    Name(gTlasAlt.Get(), L"TraceSix top level, the other");
    if (gGlassTlas) { Name(gGlassTlas.Get(), L"TraceSix glass top level"); Name(gGlassAlt.Get(), L"TraceSix glass top level, the other"); }
    Name(gInstBuf.Get(), L"TraceSix instances");
    Name(gGeoBuf.Get(), L"TraceSix geometry rows");
    Name(gUV.Get(), L"TraceSix texture coordinates");
    Name(gCol.Get(), L"TraceSix vertex colours");
    for (size_t i = 0; i < gBlasPools.size(); i++)
    {
        wchar_t nm[64];
        swprintf_s(nm, L"TraceSix bottom level batch %u", (unsigned)i);
        Name(gBlasPools[i].Get(), nm);
    }
    Log("[TraceSixRT] Scene built: %d meshes (%d with triangles, %d unreadable), %d placed, %.2f million triangles, %d of %d geometries alpha-tested. "
        "Video memory kept: positions %.0f MB + indices %.0f MB + bottom-level structures %.0f MB (%.0f MB before compaction, largest batch %.0f MB) + top level %.1f MB + instances %.1f MB. "
        "Render-thread time %.0f ms: read-back and upload %.0f ms (%.0f MB in %d batches, %.0f ms of it waiting on the game's GPU), bottom-level builds %.0f ms, compaction %.0f ms, top level %.0f ms.",
        (int)n, built, skipped, (int)id.size(), tris / 1e6, cutouts, (int)(rows.size() / 8),
        posBytes * mb, idxBytes * mb, compactTotal * mb, poolTotal * mb, peakPool * mb, tp.ResultDataMaxSizeInBytes * mb, id.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC) * mb,
        tTlas - t0, tRead - t0, bytesRead * mb, batches, tWait, tBuild, tCompact, tTlas - tBlas);
    (void)instBytes;
    if (glassOwn) Log("[TraceSixRT] See-through glass: %d of the placed meshes hold some; the rays look for it in a top level of their own.", (int)glassId.size());
    else Log("[TraceSixRT] See-through glass: no top level of its own could be made; the rays look for it in the whole map's.");
    UploadMaterials(uvBytes, colBytes);
    double vramAfter = 0.0, vramBudget2 = 0.0, vramSys2 = 0.0;
    if (vramRead && VramNow(vramAfter, vramBudget2, vramSys2))
        Log("[TraceSixRT] Video memory of this process: %.2f GB before the scene build, %.2f GB after it (%+.2f GB: geometry %+.2f, bottom-level structures %+.2f, top level %+.2f, materials %+.2f), of a %.2f GB budget (%.2f GB moved out to system memory).",
            vramBefore, vramAfter, vramAfter - vramBefore, vGeo - vramBefore, vBlas - vGeo, vTlas - vBlas, vramAfter - vTlas, vramBudget2, vramSys2);
    gSceneReady = 1;
    gStatus = RT_READY;
}

//--- the per-frame trace ------------------------------------------------------------------------------

static DXGI_FORMAT Typed(DXGI_FORMAT f)
{
    switch (f)
    {
    case DXGI_FORMAT_R32G32B32A32_TYPELESS: return DXGI_FORMAT_R32G32B32A32_FLOAT;
    case DXGI_FORMAT_R16G16B16A16_TYPELESS: return DXGI_FORMAT_R16G16B16A16_FLOAT;
    case DXGI_FORMAT_R32_TYPELESS: return DXGI_FORMAT_R32_FLOAT;
    case DXGI_FORMAT_R16_TYPELESS: return DXGI_FORMAT_R16_FLOAT;
    case DXGI_FORMAT_R8G8B8A8_TYPELESS: return DXGI_FORMAT_R8G8B8A8_UNORM;
    case DXGI_FORMAT_R10G10B10A2_TYPELESS: return DXGI_FORMAT_R10G10B10A2_UNORM;
    default: return f;
    }
}

// Is this Unity texture another one than the shared one's? Its address alone does not tell: a freed texture's address goes to
// the next one made, which may have another size (a scope picture whose size changes while aiming). Taken for the old one, its
// shared copy would be replaced under a running trace and the descriptors left naming the freed one.
static int gSameAddress = 0;
static bool OtherTexture(const SharedTex& st, void* unityPtr)
{
    if (st.unity != unityPtr) return true;
    if (!unityPtr || !st.tex11) return false;
    D3D11_TEXTURE2D_DESC d = {};
    ((ID3D11Texture2D*)unityPtr)->GetDesc(&d);
    if (st.w == d.Width && st.h == d.Height && st.fmt == Typed(d.Format)) return false;
    if (gSameAddress++ == 0 || gVerbose)
        Log("[TraceSixRT] A new %ux%u texture came at the address of a freed %ux%u one (%d so far): shared anew.", d.Width, d.Height, st.w, st.h, gSameAddress);
    return true;
}

// A D3D12 texture shared into D3D11, the size and format of a Unity texture (the FSR4 bridge's EnsureSharedTex:
// which resource flags D3D11 accepts on a shared texture differs by format and driver - tried in turn).
static bool EnsureShared(SharedTex& st, void* unityPtr, bool uav, const char* label)
{
    ID3D11Texture2D* unity = (ID3D11Texture2D*)unityPtr;
    D3D11_TEXTURE2D_DESC ud = {};
    unity->GetDesc(&ud);
    if (st.tex11 && st.unity == unityPtr && st.w == ud.Width && st.h == ud.Height && st.fmt == Typed(ud.Format)) return true;
    st = SharedTex{};
    DXGI_FORMAT f = Typed(ud.Format);
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_FLAGS u = uav ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
    D3D12_RESOURCE_FLAGS combos[] = {
        D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | u, u,
        D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | u | D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS };
    std::string tried;
    for (D3D12_RESOURCE_FLAGS c : combos)
    {
        char why[160];
        D3D12_RESOURCE_DESC rd = {};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        rd.Width = ud.Width;
        rd.Height = ud.Height;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = f;
        rd.SampleDesc = {1, 0};
        rd.Flags = c;
        ComPtr<ID3D12Resource> r;
        HRESULT hr = g12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r));
        if (FAILED(hr)) { snprintf(why, sizeof(why), "; flags 0x%x: D3D12 CreateCommittedResource failed (0x%08lX)", (unsigned)c, (unsigned long)hr); tried += why; continue; }
        HANDLE h = nullptr;
        hr = g12->CreateSharedHandle(r.Get(), nullptr, GENERIC_ALL, nullptr, &h);
        if (FAILED(hr)) { snprintf(why, sizeof(why), "; flags 0x%x: CreateSharedHandle failed (0x%08lX)", (unsigned)c, (unsigned long)hr); tried += why; continue; }
        ComPtr<ID3D11Texture2D> t;
        hr = g11_1->OpenSharedResource1(h, IID_PPV_ARGS(&t));
        CloseHandle(h);
        if (FAILED(hr)) { snprintf(why, sizeof(why), "; flags 0x%x: D3D11 OpenSharedResource1 failed (0x%08lX)", (unsigned)c, (unsigned long)hr); tried += why; continue; }
        st.res12 = r; st.tex11 = t; st.unity = unityPtr; st.w = ud.Width; st.h = ud.Height; st.fmt = f;
        return true;
    }
    Log("[TraceSixRT] could not share the %s texture (%ux%u, format %d)%s", label, ud.Width, ud.Height, (int)f, tried.c_str());
    return false;
}

// Per-frame parameters, in slots: C# writes slot n on the main thread and the events for slot n read it on the
// render thread, which can be a frame behind (the FSR4 bridge's scheme).
// A trace is two events: Issue (16 + slot: this frame's rays handed over, the trace started on the compute
// queue) and Collect (20 + slot: D3D11 waits for it, the results copied back). GiRtCamera sends Issue before the
// game's reflections and lighting ("Trace During Lighting") so the GPU traces while it lights the frame, and Collect
// where the light is needed; or both back to back, as before.
static const int kSlots = 4;
static const int kConst = 32;    // the shader's cbuffer: 8 float4
static const int kOut = 5;       // where the rays ended: the hit, the second bounce, the lamps, the cell read (gHit, gHitB, gHitC, gHitD, gHitE)
static const int kMaxLamps = 64; // the lamp arrays' size (GiLamps.Max)
static const int kLampFloats = 16;   // per lamp: pos, dir, col, up
struct FrameParams { void* rayO; void* rayD; void* rayV; void* open; void* out[kOut]; float c[kConst]; float lamps[kMaxLamps * kLampFloats];
                     void* aoO; void* aoN; void* ao;      // (RtSetAo) the AO rays' starts and normals in, the AO out (null = none)
                     void* reflO; void* reflD; void* reflOut[4];      // (RtSetRefl) ReflectSix's reflection rays in; hit, lamp, cell, colour out
                     void* alb; void* sunO; void* sunOut;             // (RtSetExtra) each light ray's hit colour out; the sun's rays in, its shadow out
                     void* lampO;                                     // (RtSetExtra) the picture's lamp shadow rays in (their ends: gSunOut yzw)
                     void* sunTint; };                                // (RtSetExtra) what coloured glass lets through toward the sun, out
static FrameParams gFrame[kSlots];
static std::mutex gFrameMutex;
// "Ray-Traced Sun Shadows In Scopes": the scope camera's own sun rays (GiRtScope, RtSetScope) - CSSun again, from
// the scope's ray starts into its own shadow (and glass colour), on a command list of its own with a descriptor table of its
// own (the heap's second half: the sun's views the scope's, the atlases the same, the rest empty). Started at the scope's
// BeforeLighting (28 + slot), collected before its sun's shadow mask (32 + slot). Its constants are C#'s, whole.
// an extra set's frame: its rays in (o: starts; d: directions, reflection and light sets), its outputs (a sun set: shadow,
// glass colour; a reflection set: hit, lamp, cell, colour; the light set: CSMain's five ray ends and the hit colours), the
// constants
static const int kXOut = kOut + 1;
struct ExtraParams { void* o; void* d; void* out[kXOut]; float c[kConst];
                     void* lampO; int lampCount; float lamps[kMaxLamps * kLampFloats];   // (RtSetScopeLamps) set 0's lamp shadow rays; the light set's lamp list
                     void* v; void* open; };   // (RtSetScopeLight) the light set's reuse rays' ends and open cells (null = none)

static SharedTex gRayOTex, gRayDTex, gOpenTex;   // the rays in (TraceSix's RTRAYS pass makes them); which cells hold light (CELLOPEN)
static SharedTex gRayVTex;                       // the reuse rays' ends (RTRAYS, "Reuse Ray Samples")
static void* gRayVUnity = nullptr;
static SharedTex gOutTex[kOut];                  // where they ended out
// "Ambient Occlusion" = Ray Traced: the AO rays (TraceSix's RTAORAYS pass, one per picture pixel) in, the AO out.
// A texture that will not share turns the AO off for the session, not the ray tracing.
static SharedTex gAoOTex, gAoNTex, gAoTex;
static bool gAoFailed = false;
static void* gPendingAo[kSlots] = {};
static bool gAoRan[3] = {};
static double gAoSum = 0.0;
static int gAoN = 0;
// SSRSix's off-screen reflection rays (one mirror ray per traced pixel) in, their ends out - the hit, the lamp,
// the cell - for GISixProbes RTREFLSHADE to light. A texture that will not share turns them off for the session.
static const int kReflOut = 4;
static SharedTex gReflOTex, gReflDTex, gReflOutTex[kReflOut];
static const int kTable = 16 + kOut + kReflOut;   // descriptors in one table (the root signature's ranges); the heap holds two
static bool gReflFailed = false;
static void* gPendingRefl[kSlots][kReflOut] = {};
static bool gReflRan[3] = {};
static double gReflSum = 0.0;
static int gReflN = 0;
// Each light ray's first hit's colour (CSMain); the sun's shadow (CSSun: rays in, shadow out) - on a command list
// of its own, signalled before the rest (gPendingSun), collected by event 24 + slot from the game's lighting.
static SharedTex gAlbTex, gSunOTex, gSunOutTex;
static SharedTex gLampOTex;          // the picture's lamp shadow rays (CSSun's LampDirect, c[29] bit 2)
static bool gLampFailed = false;
static SharedTex gSunTintTex;        // the sun rays' glass colour (CSSun's GlassThrough, c[29] bit 4)
static bool gTintFailed = false;
static void* gPendingSunTint[kSlots] = {};
static bool gSunFailed = false, gAlbFailed = false;
static void* gPendingAlb[kSlots] = {};
static UINT64 gPendingSun[kSlots] = {};
static void* gPendingSunOut[kSlots] = {};
static bool gSunRan[3] = {};
static double gSunSum = 0.0;
static int gSunN = 0;
static void* gOpenUnity = nullptr;
// A started trace not yet collected: the fence value its end signals, and where its results go (per slot), and the
// last one started (Issue makes D3D11 wait for it before handing over another: the fence must only ever rise).
static UINT64 gPending[kSlots] = {};
static void* gPendingOut[kSlots][kOut] = {};
static UINT64 gUncollected = 0;

static ComPtr<ID3D12RootSignature> gRoot;
static ComPtr<ID3D12PipelineState> gPso;
static ComPtr<ID3D12PipelineState> gPsoAo;   // CSAo, on the same root signature (null: it failed to build - no AO)
static ComPtr<ID3D12PipelineState> gPsoRefl; // CSRefl, the same (null: no reflection rays)
static ComPtr<ID3D12PipelineState> gPsoCells, gPsoPanel; // CSCells, the same (null: the light cells march the voxels)
static ComPtr<ID3D12PipelineState> gPsoSun;  // CSSun, the same (null: no sun shadows)
static ComPtr<ID3D12PipelineState> gPsoSunMap;  // CSSunMap, the fog's sun shadow map (null: none)
static ComPtr<ID3D12DescriptorHeap> gHeap;
static UINT gHeapStep = 0;
static const int kRing = 3;
static ComPtr<ID3D12CommandAllocator> gAlloc[kRing];   // (compute: the trace runs on gCompute)
static ComPtr<ID3D12Resource> gLampBuf[kRing];   // the frame's lamps (upload heap, one per ring slot: the GPU may still read the last one)
static UINT64 gAllocFence[kRing] = {};
static bool gAllocUsed[kRing] = {};
static ComPtr<ID3D12GraphicsCommandList4> gList;
static ComPtr<ID3D12CommandAllocator> gAllocSun[kRing];   // the sun's command list, run and signalled first
static ComPtr<ID3D12GraphicsCommandList4> gListSun;
// The extra ray sets: a kernel again, on a list, a ring and a descriptor table of
// each set's own (the heap's table 1 + set), from rays C# draws and hands over. Sun sets run CSSun (RtSetExtraSun: 0 = the
// scope's sun shadow, GiRtScope, events 28 / 32 + slot; 2 = unused, 52 / 56).
// Set 3 (RtSetExtraRefl, events 60 / 64) is the light cells' rays: CSRefl with gVis.z = 2 (the map alone), from
// GiProbes' update (GiRtCells); it refreshes the top level itself while the main trace is not running (VR).
// No set touches another's textures, pending collects or timings.
// Set 1 (events 44 / 48) is the fog's sun shadow map: CSSunMap, no ray texture in (its rays come from
// its constants), riding the main trace (GiRtFogMap).
// Set 4 is the scope's light rays ("Ray-Traced Light In Scopes", GiRtCamera on the scope camera): CSMain on the scope's
// own rays, reuse rays, open cells, ray ends, hit colours and lamp list, events 72 / 76 + slot.
// Set 5 is the shadow rays toward the glowing panels ("Ray-Traced Panel Shadows", GiPanels): rays as a reflection set's,
// one output (1 / 0: gets there or not), CSPanel, riding the main trace.
static const int kExtraSets = 6;
static const bool kXRefl[kExtraSets] = { false, false, false, true, false, true };
static const bool kXMap[kExtraSets] = { false, true, false, false, false, false };
static const bool kXLight[kExtraSets] = { false, false, false, false, true, false };
static const int kXScopeLight = 4;
static const int kXPanel = 5;
struct ExtraSun
{
    ExtraParams p[kSlots];
    SharedTex o, d, out[kXOut];
    SharedTex v, open;   // the light set's reuse rays' ends and open cells
    bool failed = false;
    int atlasGen = -1;
    UINT64 pending[kSlots] = {};
    void* pendingOut[kSlots][kXOut] = {};
    double sum = 0.0;
    int n = 0;
    ComPtr<ID3D12CommandAllocator> alloc[kRing];
    UINT64 allocFence[kRing] = {};
    bool allocUsed[kRing] = {};
    ComPtr<ID3D12GraphicsCommandList4> list;
    ComPtr<ID3D12QueryHeap> queries;   // before and after its dispatch, per ring slot
    ComPtr<ID3D12Resource> queryRead;
    UINT64 no = 0;
    bool rode[kSlots] = {};   // its rays went with the main trace's hand-over: Collect collects them
    UINT64 mainAt = ~0ull;    // gMainIssues at its last run
    // a sun set's lamp shadow rays (set 0, the scope's: RtSetScopeLamps): their starts shared in, the lamp list per ring slot
    SharedTex lamp;
    bool lampFailed = false;
    bool albFailed = false;   // the light set's hit colours could not be shared
    ComPtr<ID3D12Resource> lampBuf[kRing];
};
static ExtraSun gX[kExtraSets];
// RtSetExtraRide: a set's rays for a slot ride the main trace's hand-over (Issue / Collect) instead of their own
// events. A separate hand-over costs ~0.15 ms of frame time, whatever its rays cost.
static int gXRide[kExtraSets][kSlots] = {};
// a set readied for an issue (ExtraPrepare), what ExtraRun records from
struct ExtraGo { ExtraParams f; bool refl; bool light; bool lamp; ID3D12PipelineState* pso; void* want[kXOut]; };
static bool ExtraPrepare(int x, int slot, ExtraGo& g);
static void ExtraCopyIn(int x, const ExtraGo& g);
static int ExtraRun(int x, const ExtraGo& g);
static void ExtraDone(int x, int slot, int ring, UINT64 done, const ExtraGo& g);
static void ExtraCollect(int x, int slot);
static const char* kXName[kExtraSets] = { "sun shadows in the scope", "fog sun shadow map", "sun shadows on the glass in the scope",
                                          "light cells' rays", "light rays in the scope", "shadows of the glowing panels" };
static const int kXCells = 3;
static UINT64 gMainIssues = 0;   // main traces run (Issue): the cells' set refreshes the top level when none ran since its last
static ComPtr<ID3D12QueryHeap> gQueries;
static ComPtr<ID3D12Resource> gQueryRead;
static UINT64 gTsFreq = 0;
static UINT64 gFrameNo = 0;
static double gTraceSum = 0.0, gTraceMax = 0.0, gCpuSum = 0.0;
static int gTraceN = 0, gCpuN = 0;

static void DropTextures()
{
    gRayOTex = SharedTex{}; gRayDTex = SharedTex{}; gOpenTex = SharedTex{}; gRayVTex = SharedTex{};
    gAoOTex = SharedTex{}; gAoNTex = SharedTex{}; gAoTex = SharedTex{};
    for (int s = 0; s < kSlots; s++) gPendingAo[s] = nullptr;
    gReflOTex = SharedTex{}; gReflDTex = SharedTex{};
    for (int i = 0; i < kReflOut; i++) gReflOutTex[i] = SharedTex{};
    for (int s = 0; s < kSlots; s++) for (int i = 0; i < kReflOut; i++) gPendingRefl[s][i] = nullptr;
    gAlbTex = SharedTex{}; gSunOTex = SharedTex{}; gSunOutTex = SharedTex{}; gLampOTex = SharedTex{}; gSunTintTex = SharedTex{};
    for (int x = 0; x < kExtraSets; x++)
    {
        gX[x].o = SharedTex{}; gX[x].d = SharedTex{}; gX[x].lamp = SharedTex{}; gX[x].v = SharedTex{}; gX[x].open = SharedTex{}; gX[x].atlasGen = -1;
        for (int i = 0; i < kXOut; i++) gX[x].out[i] = SharedTex{};
        for (int s = 0; s < kSlots; s++) { gX[x].pending[s] = 0; for (int i = 0; i < kXOut; i++) gX[x].pendingOut[s][i] = nullptr; }
    }
    for (int s = 0; s < kSlots; s++) gPendingSunTint[s] = nullptr;
    for (int s = 0; s < kSlots; s++) { gPendingAlb[s] = nullptr; gPendingSun[s] = 0; gPendingSunOut[s] = nullptr; }
    gRayVUnity = nullptr;
    for (int i = 0; i < kOut; i++) gOutTex[i] = SharedTex{};
    gOpenUnity = nullptr;
    for (int s = 0; s < kSlots; s++) gPending[s] = 0;
}

static void DropPipeline()
{
    gRoot.Reset(); gPso.Reset(); gPsoAo.Reset(); gPsoRefl.Reset(); gPsoCells.Reset(); gPsoPanel.Reset(); gPsoSun.Reset(); gPsoSunMap.Reset(); gHeap.Reset(); gList.Reset(); gListSun.Reset(); gQueries.Reset(); gQueryRead.Reset();
    for (int i = 0; i < kRing; i++) { gAlloc[i].Reset(); gAllocSun[i].Reset(); gLampBuf[i].Reset(); gAllocUsed[i] = false; gAllocFence[i] = 0; }
    for (int x = 0; x < kExtraSets; x++)
    {
        for (int i = 0; i < kRing; i++) { gX[x].alloc[i].Reset(); gX[x].lampBuf[i].Reset(); gX[x].allocUsed[i] = false; gX[x].allocFence[i] = 0; }
        gX[x].list.Reset(); gX[x].queries.Reset(); gX[x].queryRead.Reset();
    }
    gBuildAlloc.Reset(); gBuildList.Reset();
    gRootWind.Reset(); gPsoWind.Reset(); gWindFailed = false;
    DropTextures();
    DropDynamic();
}

// Root: t0 the scene, a table (t1 rays' starts, t2 their directions, u0-u4 where they ended, t7 which cells hold
// light, t8 the reuse rays' ends, t9 / t10 the AO rays' starts and normals, u5 the AO, t11 / t12 the reflection rays,
// u6-u9 their ends, u10 the light rays' hit colours, t14 / t15 the material atlases, t17 the sun's rays, u11 its shadow,
// t19 the picture's lamp shadow rays , u12 the sun rays' glass colour ),
// t3 the geometry table, t4 the indices, t5 the positions, t13 the tile table, t16 the texture coordinates (buffers as
// root views; t18 the vertex colours too), t6 the lamps, b0 the constants, s0 a bilinear clamped sampler; the characters:
// t20 their meshes, t21 their skinned positions, t22 their geometry table, t23 their top level, t24 their textures; t25 the glass's
// top level. CSMain, CSAo, CSRefl and CSSun share it.
static bool EnsurePipeline()
{
    if (gPso) return true;
    D3D12_DESCRIPTOR_RANGE r[13] = {};
    r[0].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[0].NumDescriptors = 2; r[0].BaseShaderRegister = 1;
    r[1].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[1].NumDescriptors = kOut; r[1].BaseShaderRegister = 0;
    r[1].OffsetInDescriptorsFromTableStart = 2;
    r[2].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[2].NumDescriptors = 2; r[2].BaseShaderRegister = 7;
    r[2].OffsetInDescriptorsFromTableStart = 2 + kOut;
    r[3].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[3].NumDescriptors = 2; r[3].BaseShaderRegister = 9;
    r[3].OffsetInDescriptorsFromTableStart = 4 + kOut;
    r[4].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[4].NumDescriptors = 1; r[4].BaseShaderRegister = 5;
    r[4].OffsetInDescriptorsFromTableStart = 6 + kOut;
    r[5].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[5].NumDescriptors = 2; r[5].BaseShaderRegister = 11;
    r[5].OffsetInDescriptorsFromTableStart = 7 + kOut;
    r[6].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[6].NumDescriptors = kReflOut; r[6].BaseShaderRegister = 6;
    r[6].OffsetInDescriptorsFromTableStart = 9 + kOut;
    r[7].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[7].NumDescriptors = 1; r[7].BaseShaderRegister = 10;
    r[7].OffsetInDescriptorsFromTableStart = 9 + kOut + kReflOut;
    r[8].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[8].NumDescriptors = 2; r[8].BaseShaderRegister = 14;
    r[8].OffsetInDescriptorsFromTableStart = 10 + kOut + kReflOut;
    r[9].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[9].NumDescriptors = 1; r[9].BaseShaderRegister = 17;
    r[9].OffsetInDescriptorsFromTableStart = 12 + kOut + kReflOut;
    r[10].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[10].NumDescriptors = 1; r[10].BaseShaderRegister = 11;
    r[10].OffsetInDescriptorsFromTableStart = 13 + kOut + kReflOut;
    r[11].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV; r[11].NumDescriptors = 1; r[11].BaseShaderRegister = 19;
    r[11].OffsetInDescriptorsFromTableStart = 14 + kOut + kReflOut;
    r[12].RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_UAV; r[12].NumDescriptors = 1; r[12].BaseShaderRegister = 12;
    r[12].OffsetInDescriptorsFromTableStart = 15 + kOut + kReflOut;
    D3D12_ROOT_PARAMETER p[16] = {};
    p[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[0].Descriptor.ShaderRegister = 0;
    p[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE; p[1].DescriptorTable.NumDescriptorRanges = 13; p[1].DescriptorTable.pDescriptorRanges = r;
    p[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[2].Descriptor.ShaderRegister = 3;
    p[3].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[3].Descriptor.ShaderRegister = 4;
    p[4].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[4].Descriptor.ShaderRegister = 5;
    p[5].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[5].Descriptor.ShaderRegister = 6;
    p[6].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS; p[6].Constants.ShaderRegister = 0; p[6].Constants.Num32BitValues = kConst;
    p[7].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[7].Descriptor.ShaderRegister = 13;
    p[8].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[8].Descriptor.ShaderRegister = 16;
    p[9].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[9].Descriptor.ShaderRegister = 18;
    for (int k = 0; k < 6; k++) { p[10 + k].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[10 + k].Descriptor.ShaderRegister = 20 + k; }
    D3D12_STATIC_SAMPLER_DESC ss = {};
    ss.Filter = D3D12_FILTER_MIN_MAG_MIP_LINEAR;
    ss.AddressU = ss.AddressV = ss.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
    ss.MaxLOD = D3D12_FLOAT32_MAX;
    ss.ShaderRegister = 0;
    ss.ShaderVisibility = D3D12_SHADER_VISIBILITY_ALL;
    D3D12_ROOT_SIGNATURE_DESC rs = {};
    rs.NumParameters = 16; rs.pParameters = p;
    rs.NumStaticSamplers = 1; rs.pStaticSamplers = &ss;
    ComPtr<ID3DBlob> blob, err;
    if (FAILED(D3D12SerializeRootSignature(&rs, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &err)) ||
        FAILED(g12->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&gRoot))))
    {
        Log("[TraceSixRT] root signature failed%s%s", err ? ": " : "", err ? (const char*)err->GetBufferPointer() : "");
        return false;
    }
    D3D12_COMPUTE_PIPELINE_STATE_DESC pd = {};
    pd.pRootSignature = gRoot.Get();
    pd.CS = { g_GISixRTTrace, sizeof(g_GISixRTTrace) };
    HRESULT hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPso));
    if (FAILED(hr)) { Log("[TraceSixRT] trace pipeline failed (0x%08lX)", (unsigned long)hr); return false; }
    pd.CS = { g_GISixRTAo, sizeof(g_GISixRTAo) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoAo));
    if (FAILED(hr)) { Log("[TraceSixRT] ambient occlusion pipeline failed (0x%08lX): no ray-traced AO", (unsigned long)hr); gPsoAo.Reset(); }
    pd.CS = { g_GISixRTRefl, sizeof(g_GISixRTRefl) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoRefl));
    if (FAILED(hr)) { Log("[TraceSixRT] reflection pipeline failed (0x%08lX): no ray-traced reflections", (unsigned long)hr); gPsoRefl.Reset(); }
    pd.CS = { g_GISixRTCells, sizeof(g_GISixRTCells) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoCells));
    if (FAILED(hr)) { Log("[TraceSixRT] light cells pipeline failed (0x%08lX): the light cells march the voxels", (unsigned long)hr); gPsoCells.Reset(); }
    pd.CS = { g_GISixRTPanel, sizeof(g_GISixRTPanel) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoPanel));
    if (FAILED(hr)) { Log("[TraceSixRT] panel shadow pipeline failed (0x%08lX): no ray-traced panel shadows", (unsigned long)hr); gPsoPanel.Reset(); }
    pd.CS = { g_GISixRTSun, sizeof(g_GISixRTSun) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoSun));
    if (FAILED(hr)) { Log("[TraceSixRT] sun shadow pipeline failed (0x%08lX): no ray-traced sun shadows", (unsigned long)hr); gPsoSun.Reset(); }
    pd.CS = { g_GISixRTSunMap, sizeof(g_GISixRTSunMap) };
    hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoSunMap));
    if (FAILED(hr)) { Log("[TraceSixRT] fog sun map pipeline failed (0x%08lX): FogSix keeps the game's sun shadow map", (unsigned long)hr); gPsoSunMap.Reset(); }
    D3D12_DESCRIPTOR_HEAP_DESC hd = {};
    hd.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV; hd.NumDescriptors = (1 + kExtraSets) * kTable; hd.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    g12->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&gHeap));
    gHeapStep = g12->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    for (int i = 0; i < kRing; i++)
    {
        g12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&gAlloc[i]));
        g12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&gAllocSun[i]));
        gLampBuf[i] = MakeBuffer(sizeof(float) * kMaxLamps * kLampFloats, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        Name(gLampBuf[i].Get(), L"TraceSix lamps");
        gAllocUsed[i] = false;
        if (!gLampBuf[i]) return false;
    }
    g12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, gAlloc[0].Get(), nullptr, IID_PPV_ARGS(&gList));
    Name(gList.Get(), L"TraceSix trace (light, AO, reflections)");
    if (gList) gList->Close();
    g12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, gAllocSun[0].Get(), nullptr, IID_PPV_ARGS(&gListSun));
    Name(gListSun.Get(), L"TraceSix sun shadow");
    if (gListSun) gListSun->Close();
    D3D12_QUERY_HEAP_DESC qh = {};
    // per ring slot: before the trace, after it, after the AO, after the reflections; before and after the sun
    qh.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qh.Count = 6 * kRing;
    g12->CreateQueryHeap(&qh, IID_PPV_ARGS(&gQueries));
    gQueryRead = MakeBuffer(8 * 6 * kRing, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
    gCompute->GetTimestampFrequency(&gTsFreq);
    return gRoot && gPso && gHeap && gList && gListSun && gQueries && gQueryRead;
}

static void WriteDescriptors()
{
    D3D12_CPU_DESCRIPTOR_HANDLE h = gHeap->GetCPUDescriptorHandleForHeapStart();
    D3D12_SHADER_RESOURCE_VIEW_DESC s = {};
    s.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D; s.Texture2D.MipLevels = 1;
    s.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    s.Format = gRayOTex.fmt;
    g12->CreateShaderResourceView(gRayOTex.res12.Get(), &s, h);
    h.ptr += gHeapStep;
    s.Format = gRayDTex.fmt;
    g12->CreateShaderResourceView(gRayDTex.res12.Get(), &s, h);
    for (int i = 0; i < kOut; i++)
    {
        h.ptr += gHeapStep;
        D3D12_UNORDERED_ACCESS_VIEW_DESC u = {};
        u.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D; u.Format = gOutTex[i].fmt;
        g12->CreateUnorderedAccessView(gOutTex[i].res12.Get(), nullptr, &u, h);
    }
    // which cells hold light: none handed over = a null view (the kernel only reads it when told to)
    h.ptr += gHeapStep;
    s.Format = gOpenTex.res12 ? gOpenTex.fmt : DXGI_FORMAT_R32_FLOAT;
    g12->CreateShaderResourceView(gOpenTex.res12 ? gOpenTex.res12.Get() : nullptr, &s, h);
    // the reuse rays' ends: none handed over = a null view (the kernel only reads it when told to)
    h.ptr += gHeapStep;
    s.Format = gRayVTex.res12 ? gRayVTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gRayVTex.res12 ? gRayVTex.res12.Get() : nullptr, &s, h);
    // the AO's rays in and the AO out: none = null views (CSAo only runs with them)
    h.ptr += gHeapStep;
    s.Format = gAoOTex.res12 ? gAoOTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gAoOTex.res12 ? gAoOTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    s.Format = gAoNTex.res12 ? gAoNTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gAoNTex.res12 ? gAoNTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    D3D12_UNORDERED_ACCESS_VIEW_DESC ua = {};
    ua.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D; ua.Format = gAoTex.res12 ? gAoTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateUnorderedAccessView(gAoTex.res12 ? gAoTex.res12.Get() : nullptr, nullptr, &ua, h);
    // the reflection rays in and their ends out: none = null views (CSRefl only runs with them)
    h.ptr += gHeapStep;
    s.Format = gReflOTex.res12 ? gReflOTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gReflOTex.res12 ? gReflOTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    s.Format = gReflDTex.res12 ? gReflDTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gReflDTex.res12 ? gReflDTex.res12.Get() : nullptr, &s, h);
    for (int i = 0; i < kReflOut; i++)
    {
        h.ptr += gHeapStep;
        ua.Format = gReflOutTex[i].res12 ? gReflOutTex[i].fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
        g12->CreateUnorderedAccessView(gReflOutTex[i].res12 ? gReflOutTex[i].res12.Get() : nullptr, nullptr, &ua, h);
    }
    // the light rays' hit colours out, the material atlases, the sun's rays in and its shadow out (none = null views)
    h.ptr += gHeapStep;
    ua.Format = gAlbTex.res12 ? gAlbTex.fmt : DXGI_FORMAT_R8G8B8A8_UNORM;
    g12->CreateUnorderedAccessView(gAlbTex.res12 ? gAlbTex.res12.Get() : nullptr, nullptr, &ua, h);
    h.ptr += gHeapStep;
    s.Format = gAtlasTex.res12 ? gAtlasTex.fmt : DXGI_FORMAT_R8G8B8A8_UNORM;
    g12->CreateShaderResourceView(gAtlasTex.res12 ? gAtlasTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    s.Format = gAtlasLowTex.res12 ? gAtlasLowTex.fmt : DXGI_FORMAT_R8G8B8A8_UNORM;
    g12->CreateShaderResourceView(gAtlasLowTex.res12 ? gAtlasLowTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    s.Format = gSunOTex.res12 ? gSunOTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gSunOTex.res12 ? gSunOTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    ua.Format = gSunOutTex.res12 ? gSunOutTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateUnorderedAccessView(gSunOutTex.res12 ? gSunOutTex.res12.Get() : nullptr, nullptr, &ua, h);
    h.ptr += gHeapStep;
    s.Format = gLampOTex.res12 ? gLampOTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateShaderResourceView(gLampOTex.res12 ? gLampOTex.res12.Get() : nullptr, &s, h);
    h.ptr += gHeapStep;
    ua.Format = gSunTintTex.res12 ? gSunTintTex.fmt : DXGI_FORMAT_R16G16B16A16_FLOAT;
    g12->CreateUnorderedAccessView(gSunTintTex.res12 ? gSunTintTex.res12.Get() : nullptr, nullptr, &ua, h);
    gDescDirty = false;
}

// A set's table, the heap's table 1 + x: every view the main table has,
// empty, but the atlases (the same as the main table's) and the set's own: a sun set's rays in (t17), shadow out (u11) and glass
// colour out (u12); a reflection set's rays in (t11 starts, t12 directions) and hit, lamp, cell and colour out (u6 - u9); the
// light set's what the main table's light rays have (t1, t2, u0 - u4, t7, t8, u10). Written when its textures or the atlases change
// (its last list done first: ExtraIssue).
static void WriteExtraDescriptors(int x)
{
    ExtraSun& X = gX[x];
    bool refl = kXRefl[x], light = kXLight[x], sun = !refl && !light;
    D3D12_CPU_DESCRIPTOR_HANDLE h0 = gHeap->GetCPUDescriptorHandleForHeapStart();
    h0.ptr += (SIZE_T)(1 + x) * kTable * gHeapStep;
    auto at = [&](int i) { D3D12_CPU_DESCRIPTOR_HANDLE h = h0; h.ptr += (SIZE_T)i * gHeapStep; return h; };
    D3D12_SHADER_RESOURCE_VIEW_DESC sd = {};
    sd.ViewDimension = D3D12_SRV_DIMENSION_TEXTURE2D; sd.Texture2D.MipLevels = 1;
    sd.Shader4ComponentMapping = D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING;
    D3D12_UNORDERED_ACCESS_VIEW_DESC u = {};
    u.ViewDimension = D3D12_UAV_DIMENSION_TEXTURE2D;
    auto srv = [&](int i, SharedTex* t, DXGI_FORMAT none)
    {
        sd.Format = t && t->res12 ? t->fmt : none;
        g12->CreateShaderResourceView(t && t->res12 ? t->res12.Get() : nullptr, &sd, at(i));
    };
    auto uav = [&](int i, SharedTex* t, DXGI_FORMAT none)
    {
        u.Format = t && t->res12 ? t->fmt : none;
        g12->CreateUnorderedAccessView(t && t->res12 ? t->res12.Get() : nullptr, nullptr, &u, at(i));
    };
    const DXGI_FORMAT H = DXGI_FORMAT_R16G16B16A16_FLOAT, C = DXGI_FORMAT_R8G8B8A8_UNORM;
    srv(0, light ? &X.o : nullptr, H); srv(1, light ? &X.d : nullptr, H);   // t1, t2 the light rays
    for (int i = 0; i < kOut; i++) uav(2 + i, light ? &X.out[i] : nullptr, H);   // u0-u4 their ends
    srv(2 + kOut, light ? &X.open : nullptr, DXGI_FORMAT_R32_FLOAT);        // t7 the open cells (none: CSRefl's cell checks are off)
    srv(3 + kOut, light ? &X.v : nullptr, H);                               // t8 the reuse rays
    srv(4 + kOut, nullptr, H); srv(5 + kOut, nullptr, H);                   // t9, t10 the AO rays
    uav(6 + kOut, nullptr, H);                                              // u5 the AO
    srv(7 + kOut, refl ? &X.o : nullptr, H); srv(8 + kOut, refl ? &X.d : nullptr, H);   // t11, t12 reflection rays
    for (int i = 0; i < kReflOut; i++) uav(9 + kOut + i, refl ? &X.out[i] : nullptr, i == 3 ? C : H);   // u6-u9 their ends
    uav(9 + kOut + kReflOut, light ? &X.out[kOut] : nullptr, C);            // u10 the hit colours
    srv(10 + kOut + kReflOut, &gAtlasTex, C);                               // t14, t15 the material atlases
    srv(11 + kOut + kReflOut, &gAtlasLowTex, C);
    srv(12 + kOut + kReflOut, sun ? &X.o : nullptr, H);                     // t17 a sun set's rays
    uav(13 + kOut + kReflOut, sun ? &X.out[0] : nullptr, H);                // u11 their shadow
    srv(14 + kOut + kReflOut, sun ? &X.lamp : nullptr, H);                  // t19 a sun set's lamp shadow rays (the scope's)
    uav(15 + kOut + kReflOut, sun ? &X.out[1] : nullptr, H);                // u12 their glass colour
    X.atlasGen = gAtlasGen;
}

static bool EnsureExtraList(int x)
{
    ExtraSun& X = gX[x];
    if (X.list) return true;
    for (int i = 0; i < kRing; i++)
        if (FAILED(g12->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&X.alloc[i])))) return false;
    if (FAILED(g12->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, X.alloc[0].Get(), nullptr, IID_PPV_ARGS(&X.list)))) return false;
    Name(X.list.Get(), L"TraceSix extra set (scope / glass)");
    X.list->Close();
    D3D12_QUERY_HEAP_DESC qh = {};
    qh.Type = D3D12_QUERY_HEAP_TYPE_TIMESTAMP; qh.Count = 2 * kRing;
    g12->CreateQueryHeap(&qh, IID_PPV_ARGS(&X.queries));
    X.queryRead = MakeBuffer(8 * 2 * kRing, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
    for (int i = 0; i < kRing; i++) { X.allocUsed[i] = false; X.allocFence[i] = 0; }
    if (!X.queries || !X.queryRead) { X.list.Reset(); return false; }
    return true;
}

// The materials C# drew (RtSetMaterials) for the scene just built: the tile table into a buffer (one entry at
// least - the trace binds it either way), the two atlases shared from D3D11 and copied once (D3D11 then waited for: the
// trace only ever reads them). None, or a texture that will not share: no tiles (the voxels' colour, cutouts by chance).
static void UploadMaterials(UINT64 uvBytes, UINT64 colBytes)
{
    void* atlas;
    void* low;
    int tile, cols;
    std::vector<float> tiles;
    {
        std::lock_guard<std::mutex> l(gSceneMutex);
        atlas = gMatAtlasIn; low = gMatAtlasLowIn; tile = gMatTileIn; cols = gMatColsIn;
        tiles.swap(gMatTilesIn);
        gMatAtlasIn = gMatAtlasLowIn = nullptr;
    }
    gMatTile = gMatCols = gMatTiles = 0;
    gAtlasTex = SharedTex{};
    gAtlasLowTex = SharedTex{};
    gDescDirty = true;
    gAtlasGen++;
    UINT64 bytes = tiles.size() >= kTileFloats ? tiles.size() * 4 : kTileFloats * 4;
    gTileBuf = MakeBuffer(bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
    Name(gTileBuf.Get(), L"TraceSix material tiles");
    ComPtr<ID3D12Resource> up = MakeBuffer(bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
    void* p = nullptr;
    if (!gTileBuf || !up || FAILED(up->Map(0, nullptr, &p))) { Log("[TraceSixRT] material table failed: no material colours"); gTileBuf.Reset(); return; }
    memset(p, 0, (size_t)bytes);
    if (!tiles.empty()) memcpy(p, tiles.data(), tiles.size() * 4);
    up->Unmap(0, nullptr);
    BeginBuildList();
    gBuildList->CopyBufferRegion(gTileBuf.Get(), 0, up.Get(), 0, bytes);
    D3D12_RESOURCE_BARRIER b;
    Transition(gTileBuf.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b);
    gBuildList->ResourceBarrier(1, &b);
    if (!SubmitBuildListAndWait()) return;
    if (!atlas || !low || tile <= 0 || cols <= 0 || tiles.size() < kTileFloats)
    {
        Log("[TraceSixRT] No material atlas handed over: hits take the voxels' colour, cutouts stop rays by chance.");
        return;
    }
    if (!EnsureShared(gAtlasTex, atlas, false, "material atlas") || !EnsureShared(gAtlasLowTex, low, false, "small material atlas"))
    {
        gAtlasTex = SharedTex{};
        gAtlasLowTex = SharedTex{};
        Log("[TraceSixRT] The material atlas could not be shared: hits take the voxels' colour.");
        return;
    }
    gCtx11->CopyResource(gAtlasTex.tex11.Get(), (ID3D11Texture2D*)atlas);
    gCtx11->CopyResource(gAtlasLowTex.tex11.Get(), (ID3D11Texture2D*)low);
    UINT64 v = ++gFenceValue;
    Signal11(v);
    gCtx11->Flush();
    if (!WaitFenceCpu(v)) { GiveUp(DeviceLost() ? "Our D3D12 device was lost" : "The material atlas copy did not finish within 10 s"); return; }
    gMatTile = tile;
    gMatCols = cols;
    gMatTiles = (int)(tiles.size() / kTileFloats);
    const double mb = 1.0 / 1048576.0;
    Log("[TraceSixRT] Materials: %d tiles of %d px (%d a row) in a %ux%u atlas and its %ux%u small copy; texture coordinates %.0f MB, vertex colours %.0f MB.",
        gMatTiles, tile, cols, gAtlasTex.w, gAtlasTex.h, gAtlasLowTex.w, gAtlasLowTex.h, uvBytes * mb, colBytes * mb);
}

// --- "Trace Non-Static Objects": the characters ---------------------------------------------------
// Traced in a top level of their own (gDynTlas, t23) beside the map's, rebuilt every frame from a few hundred instances;
// the map's stays as built. Meshes (RtDynMesh, once each): the game's buffers read back without a stall (staging, polled)
// into gDynStore - the indices, and a rigid part's float3 positions + its BLAS, built once. Every frame (RtSetDynamic): the
// skinned positions C# packed in world space (GISixDynPack) into an R32F texture, shared and copied into gDynSkin; a BLAS
// per character over its skinned parts; the top level over the characters and the rigid parts (guns, helmets).
// Textures: each mesh's first texture coordinates go into the store with it (float2); C# draws the materials into a
// tile atlas (RGBA8) as they show up, copied over (shared, then into gDynAtlas, t24) on the frames it changed. A geometry
// row is two uint4: [indices, first vertex, average colour, flags], [first texture coordinate (~0 none), tile (~0 none),
// the texture's tiling, its offset (two halves each)]; the header: instances, bounding spheres, tile size | columns << 16,
// width. The spheres (one a character: centre, radius) after the rows' room: a ray passing none skips the characters.
// Buffers decay to COMMON after every submission: their barriers start from COMMON (reads promote implicitly).
static const UINT kDynCols = 3072;                   // the packed texture: 1024 float3 vertices a row
static const UINT64 kDynRowBytes = kDynCols * 4ull;  // 12288: a row as a placed footprint (a multiple of 256)
static const int kDynMaxInst = 2048;
static const int kDynMaxRows = 32768;                // geometry rows a frame (gDynGeo, after its header)
static const UINT64 kDynUpBytes = 16ull << 20;       // per ring slot: instances, rows, the meshes arriving
static const int kDynMaxSpheres = 8;                 // more characters than this: every ray looks (no sphere test)
static const UINT64 kDynSphAt = 16 + 32ull * kDynMaxRows;   // the spheres in gDynGeo (bytes; the shader's kDynSphereAt)
static const UINT64 kDynUpInst = 0, kDynUpRows = (UINT64)kDynMaxInst * 64, kDynUpMeshes = kDynUpRows + kDynSphAt + 16ull * kDynMaxSpheres;
static const UINT64 kDynPoolBytes = 16ull << 20;     // the rigid parts' BLASes, in pools of this size
static const UINT64 kDynStageBudget = 64ull << 20;   // game buffers copied to staging per trace
static const UINT64 kDynStoreMax = 512ull << 20;     // past this no more meshes are taken (until the raid ends)

struct DynMesh
{
    int state = 0;                         // 0 its copy wanted, 1 staged (D3D11 copying), 2 in the store, -1 not traced
    ComPtr<ID3D11Buffer> vb11, ib11, uv11, stage;
    UINT vbBytes = 0, ibBytes = 0, vbAligned = 0, uvBytes = 0, uvAligned = 0;
    int stride = 0, posOffset = 0, posFormat = 0, vertexCount = 0, index32 = 0;
    int uvStride = 0, uvOffset = 0, uvFormat = 0;   // texture coordinates: 1 float2, 2 half2, 3 unorm16 x 2, 0 none
    bool uvInVb = false;                   // in the positions' buffer (rigid): read from its copy
    bool rigid = false;
    std::vector<int> subs;                 // 3 per submesh: indexStart, indexCount, baseVertex
    std::vector<int> valid;                // the submeshes traced (whole triangles, indices inside the vertices)
    UINT64 idxByte = 0, posByte = 0;       // its indices / positions in gDynStore
    UINT64 uvByte = ~0ull;                 // its texture coordinates in gDynStore (~0: none)
    D3D12_GPU_VIRTUAL_ADDRESS blas = 0;    // rigid: its bottom level
};
static std::mutex gDynMutex;
static std::unordered_map<int, DynMesh> gDynMeshes;
static std::atomic<int> gDynEpoch{1};      // raised when the meshes are dropped: C# hands them over again
// C# fills a slot (RtSetDynamic) and its event (68 + slot) takes it on the render thread, after that frame's packing in the
// command stream - the render thread can be a frame behind the main thread
struct DynFrameIn { bool set = false; void* tex = nullptr; int verts = 0; std::vector<int> ints; std::vector<float> floats;
                    void* atlas = nullptr; int atlasGen = 0, tile = 0; };
static DynFrameIn gDynSlots[kSlots];
static int gDynGenIn = 0, gDynGenDone = 0;
// the materials' tile atlas: C#'s texture and its generation (raised when tiles were drawn), copied when it changes
static void* gDynAtlasIn = nullptr;
static int gDynAtlasGenIn = 0, gDynAtlasGenDone = 0, gDynTileIn = 0;
static SharedTex gDynAtlasTex;
static ComPtr<ID3D12Resource> gDynAtlasBuf;
static UINT64 gDynAtlasCap = 0;
static UINT gDynAtlasW = 0, gDynAtlasTile = 0, gDynAtlasCols = 0;   // what gDynAtlasBuf holds (0: nothing yet)
static bool gDynAtlasFailed = false;
static void* gDynTexIn = nullptr;
static int gDynVertsIn = 0;
static std::vector<int> gDynIntsIn;
static std::vector<float> gDynFloatsIn;

static SharedTex gDynTex;
static ComPtr<ID3D12Resource> gDynSkin, gDynStore, gDynGeoBuf, gDynCharBlas, gDynScratch, gDynTlas;
static UINT64 gDynSkinCap = 0, gDynStoreCap = 0, gDynStoreUsed = 0, gDynCharCap = 0, gDynScratchCap = 0, gDynTlasCap = 0;
static std::vector<ComPtr<ID3D12Resource>> gDynPools;
static UINT64 gDynPoolUsed = 0;
static ComPtr<ID3D12Resource> gDynUp[kRing];
static BYTE* gDynUpMem[kRing] = {};
static std::vector<std::pair<UINT64, ComPtr<ID3D12Resource>>> gDynRetired;   // freed kRing traces later (gFrameNo)
static int gDynBuilds = 0;
static bool gDynLogged = false;

static void DynRetire(ComPtr<ID3D12Resource>& r)
{
    if (r) gDynRetired.emplace_back(gFrameNo, r);
    r.Reset();
}

// Everything of it (the GPU is idle: DropScene / DropPipeline).
static void DropDynamic()
{
    std::lock_guard<std::mutex> l(gDynMutex);
    gDynMeshes.clear();
    gDynEpoch++;
    gDynGenDone = gDynGenIn;
    gDynTex = SharedTex{};
    gDynSkin.Reset(); gDynStore.Reset(); gDynGeoBuf.Reset(); gDynCharBlas.Reset(); gDynScratch.Reset(); gDynTlas.Reset();
    gDynSkinCap = gDynStoreCap = gDynStoreUsed = gDynCharCap = gDynScratchCap = gDynTlasCap = 0;
    gDynAtlasTex = SharedTex{};
    gDynAtlasBuf.Reset();
    gDynAtlasCap = 0;
    gDynAtlasW = gDynAtlasTile = gDynAtlasCols = 0;
    gDynAtlasGenDone = gDynAtlasGenIn;
    gDynAtlasFailed = false;
    gDynPools.clear();
    gDynPoolUsed = 0;
    for (int i = 0; i < kRing; i++) { gDynUp[i].Reset(); gDynUpMem[i] = nullptr; }
    gDynRetired.clear();
    gDynLogged = false;
}

// Event 68 + slot: that frame's characters for the next trace (the second eye's trace reuses the build).
static void DynTake(int slot)
{
    std::lock_guard<std::mutex> l(gDynMutex);
    DynFrameIn& s = gDynSlots[slot & (kSlots - 1)];
    if (!s.set) return;
    s.set = false;
    gDynTexIn = s.tex;
    gDynVertsIn = s.verts;
    gDynIntsIn.swap(s.ints);
    gDynFloatsIn.swap(s.floats);
    gDynGenIn++;
    gDynAtlasIn = s.atlas;
    gDynAtlasGenIn = s.atlasGen;
    gDynTileIn = s.tile;
}

// The geometry table (zeroed: its header says nothing to trace until a build), made on first use.
static D3D12_GPU_VIRTUAL_ADDRESS DynGeoVA()
{
    if (!gDynGeoBuf)
    {
        gDynGeoBuf = MakeBuffer(kDynSphAt + 16ull * kDynMaxSpheres, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
        Name(gDynGeoBuf.Get(), L"TraceSix characters' geometry table");
    }
    return gDynGeoBuf ? gDynGeoBuf->GetGPUVirtualAddress() : gGeoBuf->GetGPUVirtualAddress();
}

// Root parameters 10-14 (t20-t24). Without characters: stand-ins the kernel never reads (gDynGeo's header says none).
static void BindDynamic(ID3D12GraphicsCommandList4* L)
{
    D3D12_GPU_VIRTUAL_ADDRESS geo = DynGeoVA();
    L->SetComputeRootShaderResourceView(10, gDynStore ? gDynStore->GetGPUVirtualAddress() : geo);
    L->SetComputeRootShaderResourceView(11, gDynSkin ? gDynSkin->GetGPUVirtualAddress() : geo);
    L->SetComputeRootShaderResourceView(12, geo);
    L->SetComputeRootShaderResourceView(13, gDynTlas ? gDynTlas->GetGPUVirtualAddress() : gTlas->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(14, gDynAtlasBuf ? gDynAtlasBuf->GetGPUVirtualAddress() : geo);
}

// Root parameter 15 (t25): what the looks for glass go through.
static void BindGlass(ID3D12GraphicsCommandList4* L)
{
    L->SetComputeRootShaderResourceView(15, (gGlassTlas && !gGlassWhole.load() ? gGlassTlas : gTlas)->GetGPUVirtualAddress());
}

// A buffer at least `need` bytes (grown by half again; the old one retired).
static bool DynEnsure(ComPtr<ID3D12Resource>& r, UINT64& cap, UINT64 need, D3D12_RESOURCE_STATES state, D3D12_RESOURCE_FLAGS flags, const wchar_t* name)
{
    if (r && cap >= need) return true;
    UINT64 size = need + need / 2;
    if (size < (1ull << 20)) size = 1ull << 20;
    size = (size + 65535) & ~65535ull;
    DynRetire(r);
    r = MakeBuffer(size, D3D12_HEAP_TYPE_DEFAULT, state, flags);
    cap = r ? size : 0;
    if (r) Name(r.Get(), name);
    return r != nullptr;
}

struct DynWork
{
    int ring = 0;
    bool rebuild = false;                  // a new frame from C#: the top level rebuilt
    int verts = 0;
    void* tex = nullptr;                   // the packed positions (Unity's texture), its first `rows` rows copied
    UINT rows = 0;
    void* atlas = nullptr;                 // the tile atlas (Unity's texture), copied this trace
    UINT atlasTile = 0;
    std::vector<int> ints;
    std::vector<float> floats;
    ComPtr<ID3D12Resource> oldStore;       // the store grew: what it held copied over first
    UINT64 oldStoreBytes = 0;
    struct Copy { UINT64 up, dst, bytes; };
    std::vector<Copy> copies;              // the upload buffer -> gDynStore
    std::vector<int> newRigid;             // rigid meshes whose BLAS is built on this list
    UINT64 upUsed = 0;
};

// Room in the store; a bigger one when full (what the old one holds is copied over at the start of the list).
static UINT64 DynStoreAlloc(DynWork& w, UINT64 bytes)
{
    UINT64 at = gDynStoreUsed;
    if (at + bytes > kDynStoreMax) return ~0ull;
    if (at + bytes > gDynStoreCap)
    {
        UINT64 size = (at + bytes) * 2;
        if (size < (8ull << 20)) size = 8ull << 20;
        ComPtr<ID3D12Resource> grown = MakeBuffer(size, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
        if (!grown) return ~0ull;
        Name(grown.Get(), L"TraceSix characters' meshes");
        if (gDynStore)
        {
            // (grown twice on one list: the copy is still from the store the list started with - nothing is in the middle one yet)
            if (!w.oldStore) { w.oldStore = gDynStore; w.oldStoreBytes = gDynStoreUsed; }
            gDynRetired.emplace_back(gFrameNo, gDynStore);
        }
        gDynStore = grown;
        gDynStoreCap = size;
    }
    gDynStoreUsed = at + ((bytes + 15) & ~15ull);
    return at;
}

// The CPU's part, before the hand-over (ring: this trace's slot, its last trace done): the new meshes' copies started on
// D3D11, the copied ones converted into this slot's upload buffer, this frame's characters taken from C#.
static void DynSetUp(DynWork& w, int ring)
{
    w.ring = ring;
    for (size_t i = 0; i < gDynRetired.size();)
    {
        if (gFrameNo >= gDynRetired[i].first + kRing) { gDynRetired[i] = gDynRetired.back(); gDynRetired.pop_back(); }
        else i++;
    }
    std::lock_guard<std::mutex> l(gDynMutex);
    if (!gDynUp[ring])
    {
        gDynUp[ring] = MakeBuffer(kDynUpBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        if (!gDynUp[ring] || FAILED(gDynUp[ring]->Map(0, nullptr, (void**)&gDynUpMem[ring]))) { gDynUp[ring].Reset(); gDynUpMem[ring] = nullptr; }
        else Name(gDynUp[ring].Get(), L"TraceSix characters' upload");
    }
    if (!gDynUpMem[ring]) return;
    if (gDynGenIn != gDynGenDone)
    {
        gDynGenDone = gDynGenIn;
        w.rebuild = true;
        w.ints = gDynIntsIn;
        w.floats = gDynFloatsIn;
        void* tex = gDynTexIn;
        if (tex && gDynVertsIn > 0)
        {
            D3D11_TEXTURE2D_DESC td = {};
            ((ID3D11Texture2D*)tex)->GetDesc(&td);
            UINT rows = (UINT)((gDynVertsIn + 1023) / 1024);
            bool same = gDynTex.tex11 && gDynTex.unity == tex && gDynTex.w == td.Width && gDynTex.h == td.Height;
            if (!same && gDynTex.res12) gDynRetired.emplace_back(gFrameNo, gDynTex.res12);
            if (td.Width == kDynCols && rows <= td.Height && EnsureShared(gDynTex, tex, false, "character positions")
                && gDynTex.fmt == DXGI_FORMAT_R32_FLOAT
                && DynEnsure(gDynSkin, gDynSkinCap, (UINT64)rows * kDynRowBytes, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_NONE, L"TraceSix characters' skinned positions"))
            {
                w.rows = rows;
                w.tex = tex;
                w.verts = gDynVertsIn;
            }
        }
        // the tile atlas, when C# drew into it
        if (gDynAtlasIn && gDynAtlasGenIn != gDynAtlasGenDone && !gDynAtlasFailed)
        {
            gDynAtlasGenDone = gDynAtlasGenIn;
            D3D11_TEXTURE2D_DESC ad = {};
            ((ID3D11Texture2D*)gDynAtlasIn)->GetDesc(&ad);
            bool same = gDynAtlasTex.tex11 && gDynAtlasTex.unity == gDynAtlasIn && gDynAtlasTex.w == ad.Width && gDynAtlasTex.h == ad.Height;
            if (!same && gDynAtlasTex.res12) gDynRetired.emplace_back(gFrameNo, gDynAtlasTex.res12);
            UINT tile = (UINT)gDynTileIn;
            if (tile >= 8 && ad.Width % tile == 0 && (ad.Width * 4) % 256 == 0 && EnsureShared(gDynAtlasTex, gDynAtlasIn, false, "character textures")
                && (gDynAtlasTex.fmt == DXGI_FORMAT_R8G8B8A8_UNORM || gDynAtlasTex.fmt == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB)
                && DynEnsure(gDynAtlasBuf, gDynAtlasCap, (UINT64)ad.Width * ad.Height * 4, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_NONE, L"TraceSix characters' textures"))
            {
                w.atlas = gDynAtlasIn;
                w.atlasTile = tile;
            }
            else
            {
                gDynAtlasFailed = true;
                Log("[TraceSixRT] Characters: their textures could not be handed over (%ux%u, format %d) - they keep their average colours.", ad.Width, ad.Height, (int)gDynAtlasTex.fmt);
            }
        }
    }

    // the meshes: copies started, copies read
    UINT64 staged = 0;
    for (auto& kv : gDynMeshes)
    {
        DynMesh& m = kv.second;
        if (m.state == 0)
        {
            if (staged > kDynStageBudget) continue;
            if (!m.ib11) { m.state = -1; m.vb11.Reset(); m.uv11.Reset(); continue; }
            D3D11_BUFFER_DESC id = {};
            m.ib11->GetDesc(&id);
            m.ibBytes = id.ByteWidth;
            m.vbBytes = 0;
            if (m.rigid)
            {
                D3D11_BUFFER_DESC vd = {};
                if (!m.vb11) { m.state = -1; m.ib11.Reset(); m.uv11.Reset(); continue; }
                m.vb11->GetDesc(&vd);
                UINT64 posSize = m.posFormat == 0 ? 12 : 6;
                if (m.vertexCount <= 0 || m.stride <= 0 || (UINT64)m.posOffset + ((UINT64)m.vertexCount - 1) * (UINT64)m.stride + posSize > vd.ByteWidth)
                { m.state = -1; m.vb11.Reset(); m.ib11.Reset(); m.uv11.Reset(); continue; }
                m.vbBytes = vd.ByteWidth;
            }
            m.vbAligned = (m.vbBytes + 15) & ~15u;
            // the texture coordinates: from the positions' copy, or their own stream's buffer
            m.uvBytes = 0;
            if (m.uvFormat > 0 && !m.uvInVb && m.uv11)
            {
                D3D11_BUFFER_DESC ud = {};
                m.uv11->GetDesc(&ud);
                m.uvBytes = ud.ByteWidth;
            }
            {
                UINT64 uvSize = m.uvFormat == 1 ? 8 : 4;
                UINT64 have = m.uvInVb ? m.vbBytes : m.uvBytes;
                if (m.uvFormat <= 0 || m.vertexCount <= 0 || m.uvStride <= 0 || (UINT64)m.uvOffset + ((UINT64)m.vertexCount - 1) * (UINT64)m.uvStride + uvSize > have)
                { m.uvFormat = 0; m.uvBytes = 0; }
            }
            m.uvAligned = (m.uvBytes + 15) & ~15u;
            D3D11_BUFFER_DESC sd = {};
            sd.ByteWidth = m.vbAligned + m.uvAligned + m.ibBytes;
            sd.Usage = D3D11_USAGE_STAGING;
            sd.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
            if (m.ibBytes == 0 || FAILED(g11->CreateBuffer(&sd, nullptr, &m.stage))) { m.state = -1; m.vb11.Reset(); m.ib11.Reset(); m.uv11.Reset(); continue; }
            if (m.rigid)
            {
                D3D11_BOX vb = { 0, 0, 0, m.vbBytes, 1, 1 };
                gCtx11->CopySubresourceRegion(m.stage.Get(), 0, 0, 0, 0, m.vb11.Get(), 0, &vb);
            }
            if (m.uvBytes > 0)
            {
                D3D11_BOX ub = { 0, 0, 0, m.uvBytes, 1, 1 };
                gCtx11->CopySubresourceRegion(m.stage.Get(), 0, m.vbAligned, 0, 0, m.uv11.Get(), 0, &ub);
            }
            D3D11_BOX ib = { 0, 0, 0, m.ibBytes, 1, 1 };
            gCtx11->CopySubresourceRegion(m.stage.Get(), 0, m.vbAligned + m.uvAligned, 0, 0, m.ib11.Get(), 0, &ib);
            m.vb11.Reset();
            m.ib11.Reset();
            m.uv11.Reset();
            m.state = 1;
            staged += sd.ByteWidth;
        }
        else if (m.state == 1)
        {
            UINT64 isz = m.index32 ? 4 : 2, count = m.ibBytes / isz;
            UINT64 idxLen = ((count * isz + 3) & ~3ull) + 4;   // (+4: a 16-bit triangle is read 8 bytes from the 4-byte boundary before it)
            UINT64 posLen = m.rigid ? (UINT64)m.vertexCount * 12 : 0;
            UINT64 uvLen = m.uvFormat > 0 ? (UINT64)m.vertexCount * 8 : 0;
            if (idxLen + posLen + uvLen > kDynUpBytes - kDynUpMeshes) { m.stage.Reset(); m.state = -1; continue; }
            if (kDynUpMeshes + w.upUsed + idxLen + posLen + uvLen > kDynUpBytes) continue;   // (next frame)
            D3D11_MAPPED_SUBRESOURCE ms = {};
            HRESULT hr = gCtx11->Map(m.stage.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &ms);
            if (hr == DXGI_ERROR_WAS_STILL_DRAWING) continue;
            if (FAILED(hr)) { m.state = -1; m.stage.Reset(); continue; }
            const BYTE* base = (const BYTE*)ms.pData;
            const BYTE* ip = base + m.vbAligned + m.uvAligned;
            // whole triangles, every index inside the vertices (a BLAS build reading past them is undefined)
            m.valid.clear();
            for (size_t s = 0; s + 2 < m.subs.size(); s += 3)
            {
                int start = m.subs[s], n = m.subs[s + 1], bv = m.subs[s + 2];
                if (n < 3 || start < 0 || bv < 0 || bv >= m.vertexCount || (UINT64)start + (UINT64)n > count) continue;
                UINT32 hi = 0;
                for (int k = 0; k < n; k++)
                {
                    UINT32 v = m.index32 ? ((const UINT32*)ip)[start + k] : ((const UINT16*)ip)[start + k];
                    if (v > hi) hi = v;
                }
                if ((UINT64)hi + (UINT64)bv >= (UINT64)m.vertexCount) continue;
                m.valid.push_back((int)(s / 3));
            }
            UINT64 at = m.valid.empty() ? ~0ull : DynStoreAlloc(w, idxLen + posLen + uvLen);
            if (at == ~0ull) { gCtx11->Unmap(m.stage.Get(), 0); m.stage.Reset(); m.state = -1; continue; }
            BYTE* up = gDynUpMem[ring] + kDynUpMeshes + w.upUsed;
            memcpy(up, ip, (size_t)(count * isz));
            memset(up + count * isz, 0, (size_t)(idxLen - count * isz));
            if (m.rigid)
            {
                float* p = (float*)(up + idxLen);
                const BYTE* v = base + m.posOffset;
                for (int i = 0; i < m.vertexCount; i++, v += m.stride, p += 3)
                {
                    if (m.posFormat == 0) memcpy(p, v, 12);
                    else { UINT16 hv[3]; memcpy(hv, v, 6); p[0] = Half(hv[0]); p[1] = Half(hv[1]); p[2] = Half(hv[2]); }
                }
            }
            if (uvLen > 0)
            {
                float* t = (float*)(up + idxLen + posLen);
                const BYTE* v = (m.uvInVb ? base : base + m.vbAligned) + m.uvOffset;
                for (int i = 0; i < m.vertexCount; i++, v += m.uvStride, t += 2)
                {
                    if (m.uvFormat == 1) memcpy(t, v, 8);
                    else
                    {
                        UINT16 hv[2];
                        memcpy(hv, v, 4);
                        if (m.uvFormat == 2) { t[0] = Half(hv[0]); t[1] = Half(hv[1]); }
                        else { t[0] = hv[0] / 65535.0f; t[1] = hv[1] / 65535.0f; }
                    }
                }
            }
            gCtx11->Unmap(m.stage.Get(), 0);
            m.stage.Reset();
            w.copies.push_back({ kDynUpMeshes + w.upUsed, at, idxLen + posLen + uvLen });
            w.upUsed += (idxLen + posLen + uvLen + 15) & ~15ull;
            m.idxByte = at;
            m.posByte = at + idxLen;
            m.uvByte = uvLen > 0 ? at + idxLen + posLen : ~0ull;
            if (m.rigid) w.newRigid.push_back(kv.first);
            else m.state = 2;
        }
    }
}

// A triangle geometry over float3 positions at vb and indices at ib.
static D3D12_RAYTRACING_GEOMETRY_DESC DynGeometry(D3D12_GPU_VIRTUAL_ADDRESS vb, UINT vertexCount, D3D12_GPU_VIRTUAL_ADDRESS ib, bool index32, int indexCount)
{
    D3D12_RAYTRACING_GEOMETRY_DESC g = {};
    g.Type = D3D12_RAYTRACING_GEOMETRY_TYPE_TRIANGLES;
    g.Flags = D3D12_RAYTRACING_GEOMETRY_FLAG_OPAQUE;
    g.Triangles.VertexBuffer.StartAddress = vb;
    g.Triangles.VertexBuffer.StrideInBytes = 12;
    g.Triangles.VertexFormat = DXGI_FORMAT_R32G32B32_FLOAT;
    g.Triangles.VertexCount = vertexCount;
    g.Triangles.IndexBuffer = ib;
    g.Triangles.IndexFormat = index32 ? DXGI_FORMAT_R32_UINT : DXGI_FORMAT_R16_UINT;
    g.Triangles.IndexCount = (UINT)(indexCount / 3 * 3);
    return g;
}

static void DynPrebuild(const std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>& geos, D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS flags,
                        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO& pre)
{
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS bi = {};
    bi.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
    bi.Flags = flags;
    bi.NumDescs = (UINT)geos.size();
    bi.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    bi.pGeometryDescs = geos.data();
    g12->GetRaytracingAccelerationStructurePrebuildInfo(&bi, &pre);
}

static void DynBuildBlas(ID3D12GraphicsCommandList4* L, const std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>& geos, D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS flags,
                         D3D12_GPU_VIRTUAL_ADDRESS dest, D3D12_GPU_VIRTUAL_ADDRESS scratch)
{
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC d = {};
    d.Inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
    d.Inputs.Flags = flags;
    d.Inputs.NumDescs = (UINT)geos.size();
    d.Inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    d.Inputs.pGeometryDescs = geos.data();
    d.DestAccelerationStructureData = dest;
    d.ScratchAccelerationStructureData = scratch;
    L->BuildRaytracingAccelerationStructure(&d, 0, nullptr);
}

// The GPU's part, on the trace's first list: the meshes and this frame's positions into place, the bottom levels, the top level.
static void DynBuild(ID3D12GraphicsCommandList4* L, DynWork& w)
{
    if (!w.rebuild && w.copies.empty()) return;
    std::lock_guard<std::mutex> lk(gDynMutex);
    if (!gDynUpMem[w.ring]) return;
    ID3D12Resource* up = gDynUp[w.ring].Get();
    BYTE* upMem = gDynUpMem[w.ring];
    const auto fastBuild = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_BUILD;
    const auto fastTrace = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
    const auto AS = D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE;
    const auto UAVF = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    const auto COM = D3D12_RESOURCE_STATE_COMMON, READ = D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, DST = D3D12_RESOURCE_STATE_COPY_DEST;
    D3D12_GPU_VIRTUAL_ADDRESS storeVA = gDynStore ? gDynStore->GetGPUVirtualAddress() : 0;
    bool haveSkin = w.rows > 0 && gDynSkin && gDynTex.res12;
    D3D12_GPU_VIRTUAL_ADDRESS skinVA = haveSkin ? gDynSkin->GetGPUVirtualAddress() : 0;

    //--- this frame: the instances, their geometry rows, the characters' BLAS inputs
    struct CharBuild { std::vector<D3D12_RAYTRACING_GEOMETRY_DESC> geos; UINT64 at = 0, scratchAt = 0; size_t inst = 0; };
    std::vector<CharBuild> chars;
    std::vector<D3D12_RAYTRACING_INSTANCE_DESC> inst;
    std::vector<UINT32> rows;   // 8 a row (after the header)
    auto rowCount = [&]() { return rows.size() / 8; };
    // a submesh's material: 4 ints from C# (average colour, tile, tiling, offset); none = grey, no texture
    auto material = [&](const std::vector<int>& in, size_t at, int nSub, int s, UINT64 uvFirst)
    {
        bool has = s < nSub;
        rows.push_back(has ? (UINT32)in[at + 4 * (size_t)s] : 0xff808080u);
        return std::array<UINT32, 4>{ uvFirst == ~0ull ? 0xffffffffu : (UINT32)uvFirst, has ? (UINT32)in[at + 4 * (size_t)s + 1] : 0xffffffffu,
                                      has ? (UINT32)in[at + 4 * (size_t)s + 2] : 0u, has ? (UINT32)in[at + 4 * (size_t)s + 3] : 0u };
    };
    UINT64 skinnedTris = 0;
    std::vector<float> sph;   // the characters' bounding spheres, 4 floats each
    if (w.rebuild)
    {
        const std::vector<int>& in = w.ints;
        size_t i = 0;
        auto next = [&](int& v) -> bool { if (i >= in.size()) return false; v = in[i++]; return true; };
        int nChars = 0, nRigid = 0;
        bool bad = !next(nChars) || !next(nRigid);
        for (int c = 0; c < nChars && !bad; c++)
        {
            int own = 0, parts = 0;
            if (!next(own) || !next(parts)) { bad = true; break; }
            CharBuild cb;
            size_t rowStart = rowCount();
            for (int p = 0; p < parts; p++)
            {
                int meshId = 0, first = 0, count = 0, nSub = 0;
                if (!next(meshId) || !next(first) || !next(count) || !next(nSub) || nSub < 0 || i + 4 * (size_t)nSub > in.size()) { bad = true; break; }
                size_t colAt = i;
                i += 4 * (size_t)nSub;
                auto it = gDynMeshes.find(meshId);
                if (!haveSkin || !storeVA || it == gDynMeshes.end() || it->second.state != 2 || it->second.rigid || count != it->second.vertexCount
                    || first < 0 || (UINT64)first + (UINT64)count > (UINT64)w.verts) continue;
                const DynMesh& m = it->second;
                UINT64 isz = m.index32 ? 4 : 2;
                for (int s : m.valid)
                {
                    if (rowCount() + 1 >= (size_t)kDynMaxRows) break;
                    int start = m.subs[3 * s], n = m.subs[3 * s + 1], bv = m.subs[3 * s + 2];
                    UINT64 vb = ((UINT64)first + (UINT64)bv) * 12;
                    cb.geos.push_back(DynGeometry(skinVA + vb, (UINT)(count - bv), storeVA + m.idxByte + (UINT64)start * isz, m.index32 != 0, n));
                    rows.push_back((UINT32)(m.idxByte + (UINT64)start * isz));
                    rows.push_back((UINT32)vb);
                    auto t = material(in, colAt, nSub, s, m.uvByte == ~0ull ? ~0ull : m.uvByte + (UINT64)bv * 8);
                    rows.push_back((m.index32 ? 0u : 4u) | 8u);
                    rows.insert(rows.end(), t.begin(), t.end());
                    skinnedTris += (UINT64)(n / 3);
                }
            }
            if (bad) { rows.resize(rowStart * 8); break; }
            if (cb.geos.empty() || (int)inst.size() >= kDynMaxInst) { rows.resize(rowStart * 8); continue; }
            D3D12_RAYTRACING_INSTANCE_DESC d = {};
            d.Transform[0][0] = d.Transform[1][1] = d.Transform[2][2] = 1.0f;
            d.InstanceID = (UINT)rowStart;
            d.InstanceMask = own ? 0x02 : 0x01;
            cb.inst = inst.size();
            inst.push_back(d);
            chars.push_back(std::move(cb));
        }
        size_t f = 0;
        for (int r = 0; r < nRigid && !bad; r++)
        {
            int meshId = 0, own = 0, flip = 0, nSub = 0;
            if (!next(meshId) || !next(own) || !next(flip) || !next(nSub) || nSub < 0 || i + 4 * (size_t)nSub > in.size() || f + 12 > w.floats.size()) break;
            size_t colAt = i, fAt = f;
            i += 4 * (size_t)nSub;
            f += 12;
            auto it = gDynMeshes.find(meshId);
            if (it == gDynMeshes.end() || it->second.state != 2 || !it->second.rigid || !it->second.blas || (int)inst.size() >= kDynMaxInst) continue;
            const DynMesh& m = it->second;
            if (rowCount() + m.valid.size() + 1 >= (size_t)kDynMaxRows) continue;
            if (!Placeable(&w.floats[fAt])) { gShapesOut++; continue; }
            size_t rowStart = rowCount();
            UINT64 isz = m.index32 ? 4 : 2;
            for (int s : m.valid)
            {
                rows.push_back((UINT32)(m.idxByte + (UINT64)m.subs[3 * s] * isz));
                rows.push_back((UINT32)(m.posByte + (UINT64)m.subs[3 * s + 2] * 12));
                auto t = material(in, colAt, nSub, s, m.uvByte == ~0ull ? ~0ull : m.uvByte + (UINT64)m.subs[3 * s + 2] * 8);
                rows.push_back(m.index32 ? 0u : 4u);
                rows.insert(rows.end(), t.begin(), t.end());
            }
            D3D12_RAYTRACING_INSTANCE_DESC d = {};
            memcpy(d.Transform, &w.floats[fAt], 48);
            d.InstanceID = (UINT)rowStart;
            d.InstanceMask = own ? 0x02 : 0x01;
            d.Flags = flip ? D3D12_RAYTRACING_INSTANCE_FLAG_TRIANGLE_FRONT_COUNTERCLOCKWISE : D3D12_RAYTRACING_INSTANCE_FLAG_NONE;
            d.AccelerationStructure = m.blas;
            inst.push_back(d);
        }
        // each character's sphere: 4 floats after the rigid parts' matrices
        size_t sAt = 12 * (size_t)nRigid;
        if (!bad && nChars > 0 && nChars <= kDynMaxSpheres && w.floats.size() >= sAt + 4 * (size_t)nChars)
            sph.assign(w.floats.begin() + sAt, w.floats.begin() + sAt + 4 * (size_t)nChars);
    }

    //--- sizes: the characters' BLASes and the rigid parts' new ones share one scratch, the top level reuses it after them
    UINT64 charBytes = 0, scratchBytes = 0;
    for (CharBuild& cb : chars)
    {
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
        DynPrebuild(cb.geos, fastBuild, pre);
        cb.at = charBytes;
        cb.scratchAt = scratchBytes;
        charBytes += (pre.ResultDataMaxSizeInBytes + 255) & ~255ull;
        scratchBytes += (pre.ScratchDataSizeInBytes + 255) & ~255ull;
    }
    struct RigidBuild { int id = 0; std::vector<D3D12_RAYTRACING_GEOMETRY_DESC> geos; UINT64 size = 0, scratchAt = 0; };
    std::vector<RigidBuild> rigid;
    for (int id : w.newRigid)
    {
        auto it = gDynMeshes.find(id);
        if (it == gDynMeshes.end() || !storeVA) continue;
        DynMesh& m = it->second;
        RigidBuild rb;
        rb.id = id;
        UINT64 isz = m.index32 ? 4 : 2;
        for (int s : m.valid)
        {
            int start = m.subs[3 * s], n = m.subs[3 * s + 1], bv = m.subs[3 * s + 2];
            rb.geos.push_back(DynGeometry(storeVA + m.posByte + (UINT64)bv * 12, (UINT)(m.vertexCount - bv), storeVA + m.idxByte + (UINT64)start * isz, m.index32 != 0, n));
        }
        D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
        DynPrebuild(rb.geos, fastTrace, pre);
        rb.size = (pre.ResultDataMaxSizeInBytes + 255) & ~255ull;
        rb.scratchAt = scratchBytes;
        scratchBytes += (pre.ScratchDataSizeInBytes + 255) & ~255ull;
        rigid.push_back(std::move(rb));
    }
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS ti = {};
    ti.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_TOP_LEVEL;
    ti.Flags = fastBuild;
    ti.NumDescs = (UINT)inst.size();
    ti.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
    ti.InstanceDescs = up->GetGPUVirtualAddress() + kDynUpInst;
    D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO tpre = {};
    if (!inst.empty()) g12->GetRaytracingAccelerationStructurePrebuildInfo(&ti, &tpre);
    UINT64 scratchNeed = scratchBytes > tpre.ScratchDataSizeInBytes ? scratchBytes : tpre.ScratchDataSizeInBytes;
    bool ok = true;
    if (charBytes > 0) ok = ok && DynEnsure(gDynCharBlas, gDynCharCap, charBytes, AS, UAVF, L"TraceSix characters' bottom levels");
    if (scratchNeed > 0) ok = ok && DynEnsure(gDynScratch, gDynScratchCap, scratchNeed, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, UAVF, L"TraceSix characters' build scratch");
    if (!inst.empty()) ok = ok && DynEnsure(gDynTlas, gDynTlasCap, tpre.ResultDataMaxSizeInBytes, AS, UAVF, L"TraceSix characters' top level");
    if (!ok)
    {
        Log("[TraceSixRT] Characters: no video memory for their structures - not traced this frame.");
        chars.clear(); inst.clear(); rows.clear(); rigid.clear(); sph.clear();
    }
    // the rigid parts' BLASes: kept, in pools
    for (RigidBuild& rb : rigid)
    {
        if (gDynPools.empty() || gDynPoolUsed + rb.size > gDynPools.back()->GetDesc().Width)
        {
            UINT64 size = rb.size > kDynPoolBytes ? rb.size : kDynPoolBytes;
            ComPtr<ID3D12Resource> pool = MakeBuffer(size, D3D12_HEAP_TYPE_DEFAULT, AS, UAVF);
            if (!pool) { rb.geos.clear(); continue; }
            Name(pool.Get(), L"TraceSix rigid character parts' bottom levels");
            gDynPools.push_back(pool);
            gDynPoolUsed = 0;
        }
        gDynMeshes[rb.id].blas = gDynPools.back()->GetGPUVirtualAddress() + gDynPoolUsed;
        gDynPoolUsed += rb.size;
    }

    //--- the copies
    Mark(L, "characters: copies", (int)w.copies.size());
    std::vector<D3D12_RESOURCE_BARRIER> b;
    auto tr = [&](ID3D12Resource* r, D3D12_RESOURCE_STATES a, D3D12_RESOURCE_STATES z) { D3D12_RESOURCE_BARRIER x; Transition(r, a, z, x); b.push_back(x); };
    auto flush = [&]() { if (!b.empty()) { L->ResourceBarrier((UINT)b.size(), b.data()); b.clear(); } };
    bool grew = w.oldStore && gDynStore && w.oldStore.Get() != gDynStore.Get();
    bool copyStore = !w.copies.empty() && gDynStore;
    bool copyRows = w.rebuild && DynGeoVA() && gDynGeoBuf;
    bool copySkin = haveSkin && !chars.empty();
    bool copyAtlas = w.atlas && gDynAtlasBuf && gDynAtlasTex.res12;
    if (grew)
    {
        tr(w.oldStore.Get(), COM, D3D12_RESOURCE_STATE_COPY_SOURCE);
        tr(gDynStore.Get(), COM, DST);
        flush();
        L->CopyBufferRegion(gDynStore.Get(), 0, w.oldStore.Get(), 0, w.oldStoreBytes);
        tr(w.oldStore.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, COM);
    }
    else if (copyStore) tr(gDynStore.Get(), COM, DST);
    if (copyRows) tr(gDynGeoBuf.Get(), COM, DST);
    if (copySkin) { tr(gDynSkin.Get(), COM, DST); tr(gDynTex.res12.Get(), COM, D3D12_RESOURCE_STATE_COPY_SOURCE); }
    if (copyAtlas) { tr(gDynAtlasBuf.Get(), COM, DST); tr(gDynAtlasTex.res12.Get(), COM, D3D12_RESOURCE_STATE_COPY_SOURCE); }
    flush();
    if (copyStore) for (const DynWork::Copy& c : w.copies) L->CopyBufferRegion(gDynStore.Get(), c.dst, up, c.up, c.bytes);
    if (copyRows)
    {
        if (copyAtlas) { gDynAtlasW = gDynAtlasTex.w; gDynAtlasTile = w.atlasTile; gDynAtlasCols = gDynAtlasTex.w / w.atlasTile; }
        UINT32 head[4] = { (UINT32)inst.size(), (UINT32)(sph.size() / 4), gDynAtlasW ? (gDynAtlasTile | (gDynAtlasCols << 16)) : 0u, gDynAtlasW };
        memcpy(upMem + kDynUpRows, head, 16);
        if (!rows.empty()) memcpy(upMem + kDynUpRows + 16, rows.data(), rows.size() * 4);   // (fits: kDynUpMeshes leaves 32 bytes a row)
        L->CopyBufferRegion(gDynGeoBuf.Get(), 0, up, kDynUpRows, 16 + rows.size() * 4);
        if (!sph.empty())
        {
            memcpy(upMem + kDynUpRows + kDynSphAt, sph.data(), sph.size() * 4);
            L->CopyBufferRegion(gDynGeoBuf.Get(), kDynSphAt, up, kDynUpRows + kDynSphAt, sph.size() * 4);
        }
    }
    if (copySkin)
    {
        D3D12_TEXTURE_COPY_LOCATION dst = {}, src = {};
        dst.pResource = gDynSkin.Get();
        dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        dst.PlacedFootprint.Offset = 0;
        dst.PlacedFootprint.Footprint.Format = DXGI_FORMAT_R32_FLOAT;
        dst.PlacedFootprint.Footprint.Width = kDynCols;
        dst.PlacedFootprint.Footprint.Height = w.rows;
        dst.PlacedFootprint.Footprint.Depth = 1;
        dst.PlacedFootprint.Footprint.RowPitch = (UINT)kDynRowBytes;
        src.pResource = gDynTex.res12.Get();
        src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        src.SubresourceIndex = 0;
        D3D12_BOX box = { 0, 0, 0, kDynCols, w.rows, 1 };
        L->CopyTextureRegion(&dst, 0, 0, 0, &src, &box);
    }
    if (copyAtlas)
    {
        D3D12_TEXTURE_COPY_LOCATION dst = {}, src = {};
        dst.pResource = gDynAtlasBuf.Get();
        dst.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        dst.PlacedFootprint.Offset = 0;
        dst.PlacedFootprint.Footprint.Format = gDynAtlasTex.fmt;
        dst.PlacedFootprint.Footprint.Width = gDynAtlasTex.w;
        dst.PlacedFootprint.Footprint.Height = gDynAtlasTex.h;
        dst.PlacedFootprint.Footprint.Depth = 1;
        dst.PlacedFootprint.Footprint.RowPitch = gDynAtlasTex.w * 4;
        src.pResource = gDynAtlasTex.res12.Get();
        src.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        src.SubresourceIndex = 0;
        L->CopyTextureRegion(&dst, 0, 0, 0, &src, nullptr);
    }
    // (the BLAS builds read the store and the positions in the shader-resource state)
    if (grew || copyStore) tr(gDynStore.Get(), DST, READ);
    if (copyRows) tr(gDynGeoBuf.Get(), DST, READ);
    if (copySkin) { tr(gDynSkin.Get(), DST, READ); tr(gDynTex.res12.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, COM); }
    if (copyAtlas) { tr(gDynAtlasBuf.Get(), DST, READ); tr(gDynAtlasTex.res12.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, COM); }
    flush();

    //--- the bottom levels, then the top level
    D3D12_RESOURCE_BARRIER all = {};
    all.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;   // (no resource: every UAV access - the builds before the next step)
    if (!rigid.empty()) Mark(L, "characters: new parts' bottom levels", (int)rigid.size());
    for (RigidBuild& rb : rigid)
    {
        if (rb.geos.empty()) continue;
        DynMesh& m = gDynMeshes[rb.id];
        DynBuildBlas(L, rb.geos, fastTrace, m.blas, gDynScratch->GetGPUVirtualAddress() + rb.scratchAt);
        m.state = 2;
    }
    for (int id : w.newRigid) { auto it = gDynMeshes.find(id); if (it != gDynMeshes.end() && it->second.state == 1) it->second.state = -1; }   // (no BLAS: not traced)
    if (!chars.empty()) Mark(L, "characters: their bottom levels", (int)chars.size());
    for (CharBuild& cb : chars)
    {
        D3D12_GPU_VIRTUAL_ADDRESS at = gDynCharBlas->GetGPUVirtualAddress() + cb.at;
        DynBuildBlas(L, cb.geos, fastBuild, at, gDynScratch->GetGPUVirtualAddress() + cb.scratchAt);
        inst[cb.inst].AccelerationStructure = at;
    }
    if (!w.rebuild || inst.empty()) return;
    memcpy(upMem + kDynUpInst, inst.data(), inst.size() * sizeof(D3D12_RAYTRACING_INSTANCE_DESC));
    Mark(L, "characters: top level (placed)", (int)inst.size());
    L->ResourceBarrier(1, &all);
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC td = {};
    td.Inputs = ti;
    td.DestAccelerationStructureData = gDynTlas->GetGPUVirtualAddress();
    td.ScratchAccelerationStructureData = gDynScratch->GetGPUVirtualAddress();
    L->BuildRaytracingAccelerationStructure(&td, 0, nullptr);
    L->ResourceBarrier(1, &all);
    if (!gDynLogged || (gVerbose && ++gDynBuilds % 600 == 0))
    {
        int withUv = 0;
        for (const auto& kv : gDynMeshes) if (kv.second.state == 2 && kv.second.uvByte != ~0ull) withUv++;
        Log("[TraceSixRT] Characters traced: %d instance(s) (%d skinned character(s), %llu skinned triangles rebuilt a frame), %d mesh(es) held (%d with texture coordinates, %.1f MB); textures: %s.",
            (int)inst.size(), (int)chars.size(), (unsigned long long)skinnedTris, (int)gDynMeshes.size(), withUv, gDynStoreUsed / 1048576.0,
            gDynAtlasW ? "a tile atlas" : gDynAtlasFailed ? "none (could not be handed over)" : "none yet");
    }
    gDynLogged = true;
}

// --- "Tree Wind" (see gWindMeshes) -------------------------------------------------------------------------
// Root: b0 the job (5 values), t0 the records, t1 the scene's positions, t2 the wind trees' vertices, u0 the slot's positions.
static bool EnsureWindPipeline()
{
    if (gPsoWind) return true;
    if (gWindFailed) return false;
    D3D12_ROOT_PARAMETER p[5] = {};
    p[0].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS; p[0].Constants.ShaderRegister = 0; p[0].Constants.Num32BitValues = 5;
    for (int k = 0; k < 3; k++) { p[1 + k].ParameterType = D3D12_ROOT_PARAMETER_TYPE_SRV; p[1 + k].Descriptor.ShaderRegister = k; }
    p[4].ParameterType = D3D12_ROOT_PARAMETER_TYPE_UAV; p[4].Descriptor.ShaderRegister = 0;
    D3D12_ROOT_SIGNATURE_DESC rs = {};
    rs.NumParameters = 5; rs.pParameters = p;
    ComPtr<ID3DBlob> blob, err;
    HRESULT hr = D3D12SerializeRootSignature(&rs, D3D_ROOT_SIGNATURE_VERSION_1, &blob, &err);
    if (SUCCEEDED(hr)) hr = g12->CreateRootSignature(0, blob->GetBufferPointer(), blob->GetBufferSize(), IID_PPV_ARGS(&gRootWind));
    if (SUCCEEDED(hr))
    {
        D3D12_COMPUTE_PIPELINE_STATE_DESC pd = {};
        pd.pRootSignature = gRootWind.Get();
        pd.CS = { g_GISixRTWind, sizeof(g_GISixRTWind) };
        hr = g12->CreateComputePipelineState(&pd, IID_PPV_ARGS(&gPsoWind));
    }
    if (FAILED(hr))
    {
        Log("[TraceSixRT] Tree wind: its pipeline failed (0x%08lX)%s%s: the trees' leaves keep still in the rays.", (unsigned long)hr,
            err ? ": " : "", err ? (const char*)err->GetBufferPointer() : "");
        gWindFailed = true; gRootWind.Reset(); gPsoWind.Reset();
        return false;
    }
    return true;
}

// The trees' new wind (once per RtSetTreeWind), on the frame's first list before the top level's refresh: the slots'
// positions, their bottom levels, the instances whose bottom level changed. True when the top level must be refreshed.
// restore: the list's own pipeline, set back after.
static bool WindStep(ID3D12GraphicsCommandList4* L, int ring, ID3D12PipelineState* restore)
{
    std::vector<int> inst;
    std::vector<float> rec;
    {
        std::lock_guard<std::mutex> l(gWindMutex);
        if (!gWindIn) return false;
        gWindIn = false;
        inst.swap(gWindInstIn);
        rec.swap(gWindRecIn);
    }
    if (!gWindAttr || gWindMeshes.empty() || !gInstDef || !gTlasUpd || !gPos || !EnsureWindPipeline()) return false;
    int n = (int)inst.size() < kWindSlots ? (int)inst.size() : kWindSlots;
    if (rec.size() < (size_t)n * kWindRows * 4) return false;
    const UINT64 recBytes = (UINT64)kWindSlots * kWindRows * 16, upBytes = recBytes + 2ull * kWindSlots * 8;
    if (!gWindUp[ring])
    {
        gWindUp[ring] = MakeBuffer(upBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        if (gWindUp[ring]) Name(gWindUp[ring].Get(), L"TraceSix tree wind upload");
    }
    BYTE* up = nullptr;
    D3D12_RANGE none = { 0, 0 };
    if (!gWindUp[ring] || FAILED(gWindUp[ring]->Map(0, &none, (void**)&up))) return false;
    if (n > 0) memcpy(up, rec.data(), (size_t)n * kWindRows * 16);
    // the instances whose bottom level changes (their slot in gInstDef -> it): one leaving a slot gets its own back, one
    // taking a slot the slot's (written after, so a tree moving between slots ends on its new one)
    std::unordered_map<int, D3D12_GPU_VIRTUAL_ADDRESS> blasOf;
    auto slotOf = [](int i) { return i >= 0 && i < (int)gInstSlot.size() ? gInstSlot[i] : -1; };
    auto release = [&](WindSlot& w)
    {
        auto it = gWindMeshes.find(w.mesh);
        if (w.inst >= 0 && slotOf(w.inst) >= 0 && it != gWindMeshes.end()) blasOf[slotOf(w.inst)] = it->second.blas;
        w.inst = w.mesh = -1;
        w.built = false;
    };
    for (int s = 0; s < kWindSlots; s++)
    {
        int want = s < n ? inst[s] : -1;
        int mesh = want >= 0 && want < (int)gInstMeshOf.size() ? gInstMeshOf[want] : -1;
        if (want >= 0 && (slotOf(want) < 0 || gWindMeshes.find(mesh) == gWindMeshes.end())) want = mesh = -1;
        WindSlot& w = gWindSlot[s];
        if (w.inst == want) continue;
        release(w);
        w.inst = want;
        w.mesh = mesh;
    }
    std::vector<int> active;
    std::vector<std::vector<D3D12_RAYTRACING_GEOMETRY_DESC>> geo(kWindSlots);
    const D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAGS flags = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_BUILD_FLAG_PREFER_FAST_TRACE;
    const D3D12_GPU_VIRTUAL_ADDRESS posVA = gPos->GetGPUVirtualAddress();
    for (int s = 0; s < kWindSlots; s++)
    {
        WindSlot& w = gWindSlot[s];
        if (w.inst < 0) continue;
        const WindMesh& wm = gWindMeshes[w.mesh];
        UINT64 posBytes = ((UINT64)wm.verts * 12 + 255) & ~255ull;
        if (!w.pos || w.posCap < posBytes)
        {
            DynRetire(w.pos);
            w.pos = MakeBuffer(posBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
            w.posCap = w.pos ? posBytes : 0;
            w.built = false;
            if (w.pos) Name(w.pos.Get(), L"TraceSix tree wind slot positions");
        }
        if (!w.pos) { release(w); continue; }
        // the mesh's geometry, over the slot's positions
        geo[s] = wm.geos;
        const D3D12_GPU_VIRTUAL_ADDRESS from = posVA + wm.vBase * 12;
        for (auto& g : geo[s]) g.Triangles.VertexBuffer.StartAddress = w.pos->GetGPUVirtualAddress() + (g.Triangles.VertexBuffer.StartAddress - from);
        if (!w.built)
        {
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_INPUTS in = {};
            in.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
            in.Flags = flags;
            in.NumDescs = (UINT)geo[s].size();
            in.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
            in.pGeometryDescs = geo[s].data();
            D3D12_RAYTRACING_ACCELERATION_STRUCTURE_PREBUILD_INFO pre = {};
            g12->GetRaytracingAccelerationStructurePrebuildInfo(&in, &pre);
            UINT64 need = (pre.ResultDataMaxSizeInBytes + 255) & ~255ull;
            UINT64 sneed = (pre.ScratchDataSizeInBytes + 255) & ~255ull;
            for (int j = 0; j < 2; j++)
                if (!w.blas[j] || w.blasCap[j] < need)
                {
                    DynRetire(w.blas[j]);
                    w.blas[j] = MakeBuffer(need, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_RAYTRACING_ACCELERATION_STRUCTURE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
                    w.blasCap[j] = w.blas[j] ? need : 0;
                    if (w.blas[j]) Name(w.blas[j].Get(), L"TraceSix tree wind slot bottom level");
                }
            if (!w.scratch || w.scratchCap < sneed)
            {
                DynRetire(w.scratch);
                w.scratch = MakeBuffer(sneed, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);
                w.scratchCap = w.scratch ? sneed : 0;
            }
            if (!w.blas[0] || !w.blas[1] || !w.scratch) { release(w); continue; }
        }
        active.push_back(s);
    }
    D3D12_RESOURCE_BARRIER bb[kWindSlots + 1];
    int nb = 0;
    if (!active.empty())
    {
        Mark(L, "trees bent by the wind", (int)active.size());
        for (int s : active) Transition(gWindSlot[s].pos.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, bb[nb++]);
        L->ResourceBarrier(nb, bb);
        L->SetPipelineState(gPsoWind.Get());
        L->SetComputeRootSignature(gRootWind.Get());
        L->SetComputeRootShaderResourceView(1, gWindUp[ring]->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(2, posVA);
        L->SetComputeRootShaderResourceView(3, gWindAttr->GetGPUVirtualAddress());
        for (int s : active)
        {
            const WindSlot& w = gWindSlot[s];
            const WindMesh& wm = gWindMeshes[w.mesh];
            UINT job[5] = { (UINT)(s * kWindRows), wm.verts, (UINT)(wm.vBase * 12), (UINT)wm.aByte, 0u };
            L->SetComputeRoot32BitConstants(0, 5, job, 0);
            L->SetComputeRootUnorderedAccessView(4, w.pos->GetGPUVirtualAddress());
            L->Dispatch((wm.verts + 63) / 64, 1, 1);
        }
        nb = 0;
        for (int s : active) Transition(gWindSlot[s].pos.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, bb[nb++]);
        bb[nb] = {};
        bb[nb].Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;   // (any: the traces before read the slots' bottom levels)
        nb++;
        L->ResourceBarrier(nb, bb);
        int fresh = 0;
        for (int s : active) if (!gWindSlot[s].built) fresh++;
        Mark(L, "the bent trees' bottom levels (new ones)", fresh);
        for (int s : active)
        {
            WindSlot& w = gWindSlot[s];
            D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC d = {};
            d.Inputs.Type = D3D12_RAYTRACING_ACCELERATION_STRUCTURE_TYPE_BOTTOM_LEVEL;
            d.Inputs.Flags = flags;
            d.Inputs.NumDescs = (UINT)geo[s].size();
            d.Inputs.DescsLayout = D3D12_ELEMENTS_LAYOUT_ARRAY;
            d.Inputs.pGeometryDescs = geo[s].data();
            w.cur ^= 1;
            d.DestAccelerationStructureData = w.blas[w.cur]->GetGPUVirtualAddress();
            d.ScratchAccelerationStructureData = w.scratch->GetGPUVirtualAddress();
            L->BuildRaytracingAccelerationStructure(&d, 0, nullptr);
            blasOf[slotOf(w.inst)] = d.DestAccelerationStructureData;
            if (!w.built) { w.built = true; gWindBuilds++; }
        }
        D3D12_RESOURCE_BARRIER u = {};
        u.Type = D3D12_RESOURCE_BARRIER_TYPE_UAV;   // (the bottom levels before the top level's refresh)
        L->ResourceBarrier(1, &u);
    }
    // the instances' new bottom levels (8 bytes each, into gInstDef)
    int k = 0;
    if (!blasOf.empty())
    {
        D3D12_RESOURCE_BARRIER ib;
        Transition(gInstDef.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST, ib);
        L->ResourceBarrier(1, &ib);
        for (const auto& e : blasOf)
        {
            if (e.first < 0 || k >= 2 * kWindSlots) continue;
            memcpy(up + recBytes + 8ull * k, &e.second, 8);
            L->CopyBufferRegion(gInstDef.Get(), (UINT64)e.first * sizeof(D3D12_RAYTRACING_INSTANCE_DESC) + offsetof(D3D12_RAYTRACING_INSTANCE_DESC, AccelerationStructure),
                gWindUp[ring].Get(), recBytes + 8ull * k, 8);
            k++;
        }
        Transition(gInstDef.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, ib);
        L->ResourceBarrier(1, &ib);
    }
    gWindUp[ring]->Unmap(0, nullptr);
    if (!active.empty() && restore) L->SetPipelineState(restore);
    gStats[20] = (float)active.size();
    gStats[21] = (float)gWindBuilds;
    if (!gWindLogged && !active.empty())
    {
        gWindLogged = true;
        UINT64 bytes = 0;
        for (const auto& w : gWindSlot) bytes += w.posCap + w.blasCap[0] + w.blasCap[1] + w.scratchCap;
        Log("[TraceSixRT] Tree wind: %d tree(s) near you bent by the game's wind in the rays (their slots: %.1f MB).", (int)active.size(), bytes / 1048576.0);
    }
    return !active.empty() || k > 0;
}

// The instances that moved since the last refresh (doors, swaying trees), at most kMaxMoved (the rest next time).
static void TakeMoved(std::vector<std::pair<int, std::array<float, 12>>>& moved)
{
    std::lock_guard<std::mutex> l(gInstMutex);
    moved.swap(gInstPending);
    gInstPendingAt.clear();
    if ((int)moved.size() > kMaxMoved)   // (the rest next frame)
    {
        gInstPending.assign(moved.begin() + kMaxMoved, moved.end());
        for (size_t k = 0; k < gInstPending.size(); k++) gInstPendingAt[gInstPending[k].first] = k;
        moved.resize(kMaxMoved);
    }
}

// The glass's top level after some of its instances moved (their transforms: rows of ring slot `ring`'s upload buffer).
static void RefreshGlass(ID3D12GraphicsCommandList4* L, int ring, const std::vector<std::pair<int, int>>& moved)
{
    D3D12_RESOURCE_BARRIER ib;
    Transition(gGlassDef.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST, ib);
    L->ResourceBarrier(1, &ib);
    for (const auto& mv : moved)
        L->CopyBufferRegion(gGlassDef.Get(), (UINT64)mv.first * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), gInstUp[ring].Get(), 48 * (UINT64)mv.second, 48);
    Mark(L, "the glass's top level built again (moved)", (int)moved.size());
    Transition(gGlassDef.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, ib);
    L->ResourceBarrier(1, &ib);
    UavBarrier(L, nullptr);   // (older traces read the spare one, the last build its scratch)
    std::swap(gGlassTlas, gGlassAlt);
    D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC gb = {};
    gb.Inputs = gGlassIn;
    gb.DestAccelerationStructureData = gGlassTlas->GetGPUVirtualAddress();
    gb.ScratchAccelerationStructureData = gGlassUpd->GetGPUVirtualAddress();
    L->BuildRaytracingAccelerationStructure(&gb, 0, nullptr);
    UavBarrier(L, gGlassTlas.Get());
}

// Their transforms into the instance buffer (on the GPU, from ring slot `ring`'s upload buffer, free again by then), the trees'
// wind (WindStep), then the top level built again - the triangles stay, only where they are placed changes.
static void RefreshTop(ID3D12GraphicsCommandList4* L, int ring, ID3D12PipelineState* pso, const std::vector<std::pair<int, std::array<float, 12>>>& moved)
{
    bool refresh = WindStep(L, ring, pso);   // the trees' wind: their slots' bottom levels first
    if (!moved.empty() && gInstDef && gTlasUpd)
    {
        if (!gInstUp[ring]) gInstUp[ring] = MakeBuffer(kMaxMoved * 48, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        BYTE* up = nullptr;
        D3D12_RANGE none = { 0, 0 };
        if (gInstUp[ring] && SUCCEEDED(gInstUp[ring]->Map(0, &none, (void**)&up)))
        {
            D3D12_RESOURCE_BARRIER ib;
            Transition(gInstDef.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COPY_DEST, ib);
            L->ResourceBarrier(1, &ib);
            int k = 0;
            std::vector<std::pair<int, int>> glassMoved;   // (slot in gGlassDef, row in the upload buffer)
            for (const auto& mv : moved)
            {
                int slot2 = mv.first >= 0 && mv.first < (int)gInstSlot.size() ? gInstSlot[mv.first] : -1;
                if (slot2 < 0) continue;
                if (Placeable(mv.second.data())) memcpy(up + 48 * k, mv.second.data(), 48);
                else { memcpy(up + 48 * k, kAwayPlace, 48); gShapesOut++; }   // (shrunk to nothing or broken: out of reach)
                L->CopyBufferRegion(gInstDef.Get(), (UINT64)slot2 * sizeof(D3D12_RAYTRACING_INSTANCE_DESC), gInstUp[ring].Get(), 48 * (UINT64)k, 48);
                auto gl = gGlassSlot.find(slot2);
                if (gl != gGlassSlot.end()) glassMoved.emplace_back(gl->second, k);
                k++;
            }
            gInstUp[ring]->Unmap(0, nullptr);
            Transition(gInstDef.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, ib);
            L->ResourceBarrier(1, &ib);
            refresh = refresh || k > 0;
            if (!glassMoved.empty() && gGlassTlas) RefreshGlass(L, ring, glassMoved);
        }
    }
    if (refresh)
    {
        Mark(L, "the map's top level built again (moved)", (int)moved.size());
        UavBarrier(L, nullptr);   // (older traces read the spare one, the last build its scratch)
        std::swap(gTlas, gTlasAlt);
        D3D12_BUILD_RAYTRACING_ACCELERATION_STRUCTURE_DESC ub = {};
        ub.Inputs = gTlasIn;
        ub.DestAccelerationStructureData = gTlas->GetGPUVirtualAddress();
        ub.ScratchAccelerationStructureData = gTlasUpd->GetGPUVirtualAddress();
        L->BuildRaytracingAccelerationStructure(&ub, 0, nullptr);
        UavBarrier(L, gTlas.Get());
        if (gRefreshes++ == 0) Log("[TraceSixRT] Something moved: the top level is built again on the frames something in it moves (%d instance(s) this time).", (int)moved.size());
        gStats[16] = (float)gRefreshes;
    }
}

static void Issue(int slot)
{
    slot &= kSlots - 1;
    gPending[slot] = 0;
    FrameParams& fs = gFrame[slot];
    FrameParams f;
    {
        std::lock_guard<std::mutex> l(gFrameMutex);
        f = fs;
    }
    if (!gSceneReady || !gTlas || !gGeoBuf || !f.rayO || !f.rayD) return;
    for (int i = 0; i < kOut; i++) if (!f.out[i]) return;
    if (!EnsureDevices((ID3D11Resource*)f.out[0]) || !gSceneReady) return;
    double c0 = NowMs();
    if (!EnsurePipeline()) { gStatus = RT_BUILD_FAILED; gSceneReady = 0; return; }
    static const char* outName[kOut] = { "ray end", "second bounce", "lamp pick", "second lamp pick", "cell read" };
    // ("Ambient Occlusion" = Ray Traced, c[21]: its textures handed over and its pipeline built)
    bool ao = f.aoO && f.aoN && f.ao && f.c[21] > 0.5f && gPsoAo && !gAoFailed;
    void* aoO = ao ? f.aoO : nullptr;
    void* aoN = ao ? f.aoN : nullptr;
    void* aoT = ao ? f.ao : nullptr;
    // (SSRSix's reflection rays: handed over, and the pipeline built)
    bool refl = f.reflO && f.reflD && f.reflOut[0] && f.reflOut[1] && f.reflOut[2] && f.reflOut[3] && gPsoRefl && !gReflFailed;
    void* rO = refl ? f.reflO : nullptr;
    void* rD = refl ? f.reflD : nullptr;
    bool fresh = !gRayOTex.tex11 || OtherTexture(gRayOTex, f.rayO) || OtherTexture(gRayDTex, f.rayD) || gOpenUnity != f.open || gRayVUnity != f.rayV
                 || OtherTexture(gOpenTex, f.open) || OtherTexture(gRayVTex, f.rayV)
                 || OtherTexture(gAoOTex, aoO) || OtherTexture(gAoNTex, aoN) || OtherTexture(gAoTex, aoT) || OtherTexture(gReflOTex, rO) || OtherTexture(gReflDTex, rD);
    for (int i = 0; i < kReflOut; i++) fresh = fresh || OtherTexture(gReflOutTex[i], refl ? f.reflOut[i] : nullptr);
    // the light rays' hit colours out; the sun's shadow (c[29]: its switch)
    // c[29] + 128: no light rays this frame (RT Global Illumination off) - CSMain not run, its textures left alone;
    // the sun's, the lamps', the AO's, the reflections' and the riders' rays as usual
    int sunBits = (int)(f.c[29] + 0.5f);
    bool light = (sunBits & 128) == 0;
    bool alb = f.alb && !gAlbFailed;
    bool sun = f.sunO && f.sunOut && (sunBits & 127) != 0 && gPsoSun && !gSunFailed;
    void* aT = alb ? f.alb : nullptr;
    void* sO = sun ? f.sunO : nullptr;
    void* sT = sun ? f.sunOut : nullptr;
    // the picture's lamp shadow rays: c[29]'s bit 2, through CSSun (their ends in its output's yzw)
    bool lamp = sun && f.lampO && (((int)(f.c[29] + 0.5f)) & 2) && !gLampFailed;
    void* lO = lamp ? f.lampO : nullptr;
    // the sun rays' glass colour: c[29]'s bit 4, out of CSSun
    bool tint = sun && f.sunTint && (((int)(f.c[29] + 0.5f)) & 4) && !gTintFailed;
    void* tT = tint ? f.sunTint : nullptr;
    fresh = fresh || OtherTexture(gAlbTex, aT) || OtherTexture(gSunOTex, sO) || OtherTexture(gSunOutTex, sT) || OtherTexture(gLampOTex, lO)
            || OtherTexture(gSunTintTex, tT) || gDescDirty;
    for (int i = 0; i < kOut; i++) fresh = fresh || OtherTexture(gOutTex[i], f.out[i]);
    // (new textures replace old ones a trace may still be using - and the descriptors it reads: wait it out)
    if (fresh && gFrameNo > 0)
    {
        if (!WaitIdle()) return;   // (not done: the textures it uses are left alone)
        if (gUncollected) { Wait11(gUncollected); gUncollected = 0; }
    }
    bool ok = EnsureShared(gRayOTex, f.rayO, false, "ray start") && EnsureShared(gRayDTex, f.rayD, false, "ray direction");
    for (int i = 0; i < kOut && ok; i++) ok = EnsureShared(gOutTex[i], f.out[i], true, outName[i]);
    if (ok && f.open) ok = EnsureShared(gOpenTex, f.open, false, "open cells");
    if (!f.open) gOpenTex = SharedTex{};
    gOpenUnity = f.open;
    if (ok && f.rayV) ok = EnsureShared(gRayVTex, f.rayV, false, "reuse rays");
    if (!f.rayV) gRayVTex = SharedTex{};
    gRayVUnity = f.rayV;
    if (!ok) { gStatus = RT_NO_INTEROP; gSceneReady = 0; return; }
    if (ao && !(EnsureShared(gAoOTex, aoO, false, "AO ray start") && EnsureShared(gAoNTex, aoN, false, "AO normal") && EnsureShared(gAoTex, aoT, true, "AO")))
    {
        Log("[TraceSixRT] the ambient occlusion's textures could not be shared: no ray-traced AO this session (the light rays go on)");
        gAoFailed = true;
        ao = false;
        fresh = true;
    }
    if (!ao) { gAoOTex = SharedTex{}; gAoNTex = SharedTex{}; gAoTex = SharedTex{}; }
    if (refl)
    {
        static const char* reflName[kReflOut] = { "reflection hit", "reflection lamp", "reflection cell", "reflection colour" };
        bool rok = EnsureShared(gReflOTex, f.reflO, false, "reflection ray start") && EnsureShared(gReflDTex, f.reflD, false, "reflection ray direction");
        for (int i = 0; i < kReflOut && rok; i++) rok = EnsureShared(gReflOutTex[i], f.reflOut[i], true, reflName[i]);
        if (!rok)
        {
            Log("[TraceSixRT] the reflection rays' textures could not be shared: no ray-traced reflections this session (the light rays go on)");
            gReflFailed = true;
            refl = false;
            fresh = true;
        }
    }
    if (!refl)
    {
        gReflOTex = SharedTex{}; gReflDTex = SharedTex{};
        for (int i = 0; i < kReflOut; i++) gReflOutTex[i] = SharedTex{};
    }
    if (alb && !EnsureShared(gAlbTex, aT, true, "hit colour"))
    {
        Log("[TraceSixRT] the hit colour texture could not be shared: the light rays' ends take the voxels' colour this session");
        gAlbFailed = true;
        alb = false;
        fresh = true;
    }
    if (!alb) gAlbTex = SharedTex{};
    if (sun && !(EnsureShared(gSunOTex, sO, false, "sun ray start") && EnsureShared(gSunOutTex, sT, true, "sun shadow")))
    {
        Log("[TraceSixRT] the sun shadow's textures could not be shared: no ray-traced sun shadows this session");
        gSunFailed = true;
        sun = false;
        fresh = true;
    }
    if (!sun) { gSunOTex = SharedTex{}; gSunOutTex = SharedTex{}; lamp = false; }
    if (lamp && !EnsureShared(gLampOTex, lO, false, "lamp ray start"))
    {
        Log("[TraceSixRT] the lamp rays' start texture could not be shared: no ray-traced direct lamp shadows this session");
        gLampFailed = true;
        lamp = false;
        fresh = true;
    }
    if (!lamp) gLampOTex = SharedTex{};
    if (!sun) tint = false;
    if (tint && !EnsureShared(gSunTintTex, tT, true, "sun glass colour"))
    {
        Log("[TraceSixRT] the sun's glass colour texture could not be shared: sunlight through glass is not tinted this session");
        gTintFailed = true;
        tint = false;
        fresh = true;
    }
    if (!tint) gSunTintTex = SharedTex{};
    if (fresh) WriteDescriptors();
    // This ring slot's last trace must be done before its allocator is reset and its lamp buffer rewritten (below),
    // and before anything of this frame is handed over.
    {
        int ring0 = (int)(gFrameNo % kRing);
        if (gAllocUsed[ring0] && !WaitFenceCpu(gAllocFence[ring0]))
        {
            GiveUp(DeviceLost() ? "Our D3D12 device was lost" : "The GPU did not finish a trace within 10 s");
            return;
        }
    }
    // the characters: new meshes read back, this frame's taken from C#
    DynWork dyn;
    DynSetUp(dyn, (int)(gFrameNo % kRing));
    // the extra sets riding this hand-over (the glass's rays: GiGlassSun, placed in GiRtCamera's buffer)
    ExtraGo rideGo[kExtraSets];
    bool rides[kExtraSets] = {};
    int rideRing[kExtraSets] = {};
    for (int x = 0; x < kExtraSets; x++)
    {
        int want;
        {
            std::lock_guard<std::mutex> l(gFrameMutex);
            want = gXRide[x][slot];
        }
        gX[x].rode[slot] = false;
        if (want) rides[x] = ExtraPrepare(x, slot, rideGo[x]);
    }

    // D3D11: a trace still uncollected is waited for first (the fence must only rise: a new hand-over signalled
    // before that trace's end would be lowered again by it, and the next trace would wait forever) ...
    if (gUncollected) { Wait11(gUncollected); gUncollected = 0; }
    // ... then this frame's rays (and which cells hold light) into the shared textures, and hand them over
    if (light)
    {
        gCtx11->CopyResource(gRayOTex.tex11.Get(), (ID3D11Texture2D*)f.rayO);
        gCtx11->CopyResource(gRayDTex.tex11.Get(), (ID3D11Texture2D*)f.rayD);
        if (f.rayV) gCtx11->CopyResource(gRayVTex.tex11.Get(), (ID3D11Texture2D*)f.rayV);
    }
    if (f.open) gCtx11->CopyResource(gOpenTex.tex11.Get(), (ID3D11Texture2D*)f.open);   // (CSRefl's cell check reads it too)
    if (ao)
    {
        gCtx11->CopyResource(gAoOTex.tex11.Get(), (ID3D11Texture2D*)f.aoO);
        gCtx11->CopyResource(gAoNTex.tex11.Get(), (ID3D11Texture2D*)f.aoN);
    }
    if (refl)
    {
        gCtx11->CopyResource(gReflOTex.tex11.Get(), (ID3D11Texture2D*)f.reflO);
        gCtx11->CopyResource(gReflDTex.tex11.Get(), (ID3D11Texture2D*)f.reflD);
    }
    if (sun) gCtx11->CopyResource(gSunOTex.tex11.Get(), (ID3D11Texture2D*)f.sunO);
    if (lamp) gCtx11->CopyResource(gLampOTex.tex11.Get(), (ID3D11Texture2D*)f.lampO);
    if (dyn.rows)
    {
        D3D11_BOX box = { 0, 0, 0, kDynCols, dyn.rows, 1 };
        gCtx11->CopySubresourceRegion(gDynTex.tex11.Get(), 0, 0, 0, 0, (ID3D11Texture2D*)dyn.tex, 0, &box);
    }
    if (dyn.atlas) gCtx11->CopyResource(gDynAtlasTex.tex11.Get(), (ID3D11Texture2D*)dyn.atlas);
    for (int x = 0; x < kExtraSets; x++) if (rides[x]) ExtraCopyIn(x, rideGo[x]);
    UINT64 handoff = ++gFenceValue;
    Signal11(handoff);
    gCtx11->Flush();
    gCompute->Wait(gFence12.Get(), handoff);

    // D3D12: the trace, on the compute queue - it runs beside whatever D3D11 draws until Collect. This ring slot's
    // last use must be done before its allocator is reset and its lamp buffer rewritten (it is long done) ...
    int ring = (int)(gFrameNo % kRing);
    // (its last use was waited out before the hand-over, above) ... so its timestamps are in: the GPU time of the trace three frames ago
    if (gAllocUsed[ring])
    {
        UINT64* ts = nullptr;
        D3D12_RANGE rr = { (SIZE_T)(48 * ring), (SIZE_T)(48 * ring + 48) };
        if (SUCCEEDED(gQueryRead->Map(0, &rr, (void**)&ts)))
        {
            UINT64 a = ts[6 * ring], b = ts[6 * ring + 1], c = ts[6 * ring + 2], e = ts[6 * ring + 3], s0 = ts[6 * ring + 4], s1 = ts[6 * ring + 5];
            D3D12_RANGE none = { 0, 0 };
            gQueryRead->Unmap(0, &none);
            if (b > a && gTsFreq)
            {
                double ms = (double)(b - a) * 1000.0 / (double)gTsFreq;
                gTraceSum += ms;
                if (ms > gTraceMax) gTraceMax = ms;
                gTraceN++;
            }
            if (gAoRan[ring] && c > b && gTsFreq)
            {
                gAoSum += (double)(c - b) * 1000.0 / (double)gTsFreq;
                gAoN++;
            }
            if (gReflRan[ring] && e > c && gTsFreq)
            {
                gReflSum += (double)(e - c) * 1000.0 / (double)gTsFreq;
                gReflN++;
            }
            if (gSunRan[ring] && s1 > s0 && gTsFreq)
            {
                gSunSum += (double)(s1 - s0) * 1000.0 / (double)gTsFreq;
                gSunN++;
            }
        }
        {
            double vu = 0.0, vb = 0.0, vs = 0.0;
            if (VramNow(vu, vb, vs))
            {
                if (vu > gVramPeak) gVramPeak = vu;
                if (vs > gVramSysPeak) gVramSysPeak = vs;
                if (gVramBudgetMin <= 0.0 || vb < gVramBudgetMin) gVramBudgetMin = vb;
                if (vu > vb) gVramOver++;
                gVramN++;
            }
        }
        if (gTraceN >= 300)
        {
            if (gVramN > 0 && gVerbose)
                Log("[TraceSixRT] Video memory of this process over these frames: peak %.2f GB of a %.2f GB budget, %d of %d frames over it; moved out to system memory: peak %.2f GB.",
                    gVramPeak, gVramBudgetMin, gVramOver, gVramN, gVramSysPeak);
            gVramPeak = gVramSysPeak = gVramBudgetMin = 0.0;
            gVramOver = gVramN = 0;
            gStats[12] = (float)(gTraceSum / gTraceN);
            gStats[13] = (float)gTraceMax;
            gStats[14] = (float)(gCpuN ? gCpuSum / gCpuN : 0.0);
            gStats[17] = (float)(gAoN ? gAoSum / gAoN : 0.0);
            if (gAoN > 0 && gVerbose)
                Log("[TraceSixRT] Ray-traced ambient occlusion: %.3f ms of GPU time a frame on average over %d frames (%ux%u pixels, %d ray(s) each, %.2f m).",
                    gAoSum / gAoN, gAoN, gAoTex.w, gAoTex.h, (int)f.c[23], f.c[22]);
            gAoSum = 0.0;
            gAoN = 0;
            gStats[18] = (float)(gReflN ? gReflSum / gReflN : 0.0);
            if (gReflN > 0 && gVerbose)
                Log("[TraceSixRT] Ray-traced reflections (ReflectSix's off-screen rays): %.3f ms of GPU time a frame on average over %d frames (%ux%u rays at most, each with a sun ray and a lamp ray at its end).",
                    gReflSum / gReflN, gReflN, gReflOutTex[0].w, gReflOutTex[0].h);
            gReflSum = 0.0;
            gReflN = 0;
            gStats[19] = (float)(gSunN ? gSunSum / gSunN : 0.0);
            if (gSunN > 0 && gVerbose)
                Log("[TraceSixRT] Ray-traced sun shadows: %.3f ms of GPU time a frame on average over %d frames (%ux%u rays, collected while the game lights the frame).",
                    gSunSum / gSunN, gSunN, gSunOutTex.w, gSunOutTex.h);
            gSunSum = 0.0;
            gSunN = 0;
            if (gVerbose)
            Log("[TraceSixRT] Trace: %.3f ms of GPU time a frame on average (longest %.3f) over %d frames, %u rays a frame, each with a sun ray at its end%s%s%s. Render-thread time %.3f ms a frame.",
                gTraceSum / gTraceN, gTraceMax, gTraceN, gOutTex[0].w * gOutTex[0].h,
                f.c[12] > 0.5f ? ", a lamp shadow ray" : "", f.c[13] > 0.5f ? " and a second bounce (with its own sun and lamp rays)" : "",
                gOpenTex.res12 ? (gRayVTex.res12 && f.c[17] > 0.5f ? "; the cell its end reads checked with short rays; a reuse ray" : "; the cell its end reads checked with short rays") : (gRayVTex.res12 && f.c[17] > 0.5f ? "; a reuse ray" : ""),
                gCpuN ? gCpuSum / gCpuN : 0.0);
            gTraceSum = gTraceMax = gCpuSum = 0.0;
            gTraceN = gCpuN = 0;
        }
    }
    {
        void* p = nullptr;
        if (SUCCEEDED(gLampBuf[ring]->Map(0, nullptr, &p)))
        {
            memcpy(p, f.lamps, sizeof(f.lamps));
            gLampBuf[ring]->Unmap(0, nullptr);
        }
    }
    // Doors that moved: their transforms into the instance buffer (once the last refresh, which read it, is done),
    // then the top level built again - the triangles stay, only where they are placed changes. On the first
    // command list of the frame (the sun's, when it runs).
    std::vector<std::pair<int, std::array<float, 12>>> moved;
    TakeMoved(moved);
    gMainIssues++;
    auto refreshDoors = [&](ID3D12GraphicsCommandList4* L, ID3D12PipelineState* pso) { RefreshTop(L, ring, pso, moved); };
    auto bindAll = [&](ID3D12GraphicsCommandList4* L)
    {
        ID3D12DescriptorHeap* heaps[] = { gHeap.Get() };
        L->SetDescriptorHeaps(1, heaps);
        L->SetComputeRootSignature(gRoot.Get());
        L->SetComputeRootShaderResourceView(0, gTlas->GetGPUVirtualAddress());
        L->SetComputeRootDescriptorTable(1, gHeap->GetGPUDescriptorHandleForHeapStart());
        L->SetComputeRootShaderResourceView(2, gGeoBuf->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(3, gIdx->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(4, gPos->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(5, gLampBuf[ring]->GetGPUVirtualAddress());
        L->SetComputeRoot32BitConstants(6, kConst, f.c, 0);
        L->SetComputeRootShaderResourceView(7, (gTileBuf ? gTileBuf : gGeoBuf)->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(8, (gUV ? gUV : gPos)->GetGPUVirtualAddress());
        L->SetComputeRootShaderResourceView(9, (gCol ? gCol : gPos)->GetGPUVirtualAddress());
        BindDynamic(L);
        BindGlass(L);
    };
    // (the atlases: read by every list; shared textures go back to COMMON at the end of each)
    auto atlasRead = [&](D3D12_RESOURCE_BARRIER* bb, int& nn, bool toRead)
    {
        D3D12_RESOURCE_STATES a = toRead ? D3D12_RESOURCE_STATE_COMMON : D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        D3D12_RESOURCE_STATES z = toRead ? D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE : D3D12_RESOURCE_STATE_COMMON;
        if (gAtlasTex.res12) Transition(gAtlasTex.res12.Get(), a, z, bb[nn++]);
        if (gAtlasLowTex.res12) Transition(gAtlasLowTex.res12.Get(), a, z, bb[nn++]);
    };
    // (no atlas here - none drawn, or it would not share - whatever C# asks: hits take the voxels' colour, cutouts by chance)
    if (!gAtlasTex.res12 || !gAtlasLowTex.res12 || gMatTiles == 0) f.c[26] = 0.0f;
    D3D12_RESOURCE_BARRIER b[20 + kOut + kReflOut];
    int nb = 0;

    // 1. The sun's shadow, first and on its own list: its fence value is what the game's lighting waits for
    //    (CollectSun), so it does not wait for the light rays too.
    UINT64 sunDone = 0;
    if (sun)
    {
        gAllocSun[ring]->Reset();
        gListSun->Reset(gAllocSun[ring].Get(), gPsoSun.Get());
        MarkBegin(gListSun.Get(), "sun and lamp shadows");
        refreshDoors(gListSun.Get(), gPsoSun.Get());
        DynBuild(gListSun.Get(), dyn);
        nb = 0;
        Transition(gSunOTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        Transition(gSunOutTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
        if (lamp) Transition(gLampOTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        if (tint) Transition(gSunTintTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
        atlasRead(b, nb, true);
        gListSun->ResourceBarrier(nb, b);
        bindAll(gListSun.Get());
        Mark(gListSun.Get(), "the sun's and lamps' shadow rays", sunBits);
        gListSun->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 4);
        gListSun->Dispatch((gSunOutTex.w + 7) / 8, (gSunOutTex.h + 7) / 8, 1);
        gListSun->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 5);
        gListSun->ResolveQueryData(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 4, 2, gQueryRead.Get(), 48 * ring + 32);
        nb = 0;
        Transition(gSunOTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        Transition(gSunOutTex.res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        if (lamp) Transition(gLampOTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        if (tint) Transition(gSunTintTex.res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        atlasRead(b, nb, false);
        gListSun->ResourceBarrier(nb, b);
        MarkEnd(gListSun.Get());
        gListSun->Close();
        ID3D12CommandList* ls[] = { gListSun.Get() };
        gCompute->ExecuteCommandLists(1, ls);
        sunDone = ++gFenceValue;
        Signal12(sunDone);
        MarkSent(sunDone);
    }
    gSunRan[ring] = sun;

    // 2. The light rays, the AO, the reflection rays.
    gAlloc[ring]->Reset();
    gList->Reset(gAlloc[ring].Get(), gPso.Get());
    MarkBegin(gList.Get(), "light rays and reflections");
    if (!sun) { refreshDoors(gList.Get(), gPso.Get()); DynBuild(gList.Get(), dyn); }
    nb = 0;
    Transition(gRayOTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    Transition(gRayDTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (gOpenTex.res12) Transition(gOpenTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (gRayVTex.res12) Transition(gRayVTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    for (int i = 0; i < kOut; i++) Transition(gOutTex[i].res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
    if (alb) Transition(gAlbTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
    if (ao)
    {
        Transition(gAoOTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        Transition(gAoNTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        Transition(gAoTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
    }
    if (refl)
    {
        Transition(gReflOTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        Transition(gReflDTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
        for (int i = 0; i < kReflOut; i++) Transition(gReflOutTex[i].res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
    }
    atlasRead(b, nb, true);
    gList->ResourceBarrier(nb, b);
    bindAll(gList.Get());
    gList->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring);
    // ("Half-Rate Tracing", c[18]: the traced pixels of this frame's checkerboard only - half the threads, all busy)
    UINT gx = f.c[18] > 0.5f ? (gOutTex[0].w + 1) / 2 : gOutTex[0].w;
    if (light) Mark(gList.Get(), "the light rays");
    if (light) gList->Dispatch((gx + 7) / 8, (gOutTex[0].h + 7) / 8, 1);
    gList->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 1);
    // the AO: a pipeline on the same root signature, so the bindings above stay
    if (ao)
    {
        Mark(gList.Get(), "the ambient occlusion's rays");
        gList->SetPipelineState(gPsoAo.Get());
        gList->Dispatch((gAoTex.w + 7) / 8, (gAoTex.h + 7) / 8, 1);
    }
    gAoRan[ring] = ao;
    gList->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 2);
    // SSRSix's reflection rays: the same again, on CSRefl
    if (refl)
    {
        Mark(gList.Get(), "the reflections' rays");
        gList->SetPipelineState(gPsoRefl.Get());
        gList->Dispatch((gReflOutTex[0].w + 7) / 8, (gReflOutTex[0].h + 7) / 8, 1);
    }
    gReflRan[ring] = refl;
    gList->EndQuery(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring + 3);
    gList->ResolveQueryData(gQueries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 6 * ring, 4, gQueryRead.Get(), 48 * ring);
    nb = 0;
    Transition(gRayOTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    Transition(gRayDTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (gOpenTex.res12) Transition(gOpenTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (gRayVTex.res12) Transition(gRayVTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    for (int i = 0; i < kOut; i++) Transition(gOutTex[i].res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (alb) Transition(gAlbTex.res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (ao)
    {
        Transition(gAoOTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        Transition(gAoNTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        Transition(gAoTex.res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    }
    if (refl)
    {
        Transition(gReflOTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        Transition(gReflDTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
        for (int i = 0; i < kReflOut; i++) Transition(gReflOutTex[i].res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    }
    atlasRead(b, nb, false);
    gList->ResourceBarrier(nb, b);
    Mark(gList.Get(), "the end");
    MarkEnd(gList.Get());
    gList->Close();
    ID3D12CommandList* l[] = { gList.Get() };
    gCompute->ExecuteCommandLists(1, l);
    for (int x = 0; x < kExtraSets; x++) if (rides[x]) rideRing[x] = ExtraRun(x, rideGo[x]);   // (after ours, on its signal)
    UINT64 done = ++gFenceValue;
    Signal12(done);
    MarkSent(done);
    for (int x = 0; x < kExtraSets; x++)
        if (rides[x]) { ExtraDone(x, slot, rideRing[x], done, rideGo[x]); gX[x].rode[slot] = true; }
    gAllocFence[ring] = done;
    gAllocUsed[ring] = true;
    gFrameNo++;
    gPending[slot] = done;
    for (int i = 0; i < kOut; i++) gPendingOut[slot][i] = light ? f.out[i] : nullptr;
    gPendingAo[slot] = ao ? f.ao : nullptr;
    for (int i = 0; i < kReflOut; i++) gPendingRefl[slot][i] = refl ? f.reflOut[i] : nullptr;
    gPendingAlb[slot] = alb && light ? f.alb : nullptr;
    gPendingSun[slot] = sunDone;
    gPendingSunOut[slot] = sun ? f.sunOut : nullptr;
    gPendingSunTint[slot] = tint ? f.sunTint : nullptr;
    gUncollected = done;
    gCpuSum += NowMs() - c0;
    gCpuN++;
    gStats[15] = (float)(NowMs() - c0);   // (the frame-spike line: this trace's render-thread time)
}

// The sun's shadow, from the game's lighting (the sun's LightEvent.BeforeScreenspaceMask): D3D11 waits for the sun's
// own list only (signalled before the light rays' list), then the shadow goes into the Unity texture. Nothing started for
// this slot: nothing to do.
static void CollectSun(int slot)
{
    slot &= kSlots - 1;
    UINT64 d = gPendingSun[slot];
    if (!d || !gCtx11_4 || !gFence11) return;
    gPendingSun[slot] = 0;
    Wait11(d);
    if (gSunOutTex.tex11 && gPendingSunOut[slot] == gSunOutTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingSunOut[slot], gSunOutTex.tex11.Get());
    gPendingSunOut[slot] = nullptr;
    if (gPendingSunTint[slot] && gSunTintTex.tex11 && gPendingSunTint[slot] == gSunTintTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingSunTint[slot], gSunTintTex.tex11.Get());
    gPendingSunTint[slot] = nullptr;
}

// D3D11 waits for the slot's trace, then where the rays ended goes back into the Unity textures. Nothing started:
// nothing to do (the textures keep what they held).
static void Collect(int slot)
{
    slot &= kSlots - 1;
    UINT64 done = gPending[slot];
    if (!done || !gCtx11_4 || !gFence11) return;
    gPending[slot] = 0;
    double c0 = NowMs();
    Wait11(done);
    if (gUncollected == done) gUncollected = 0;
    for (int i = 0; i < kOut; i++)
        if (gOutTex[i].tex11 && gPendingOut[slot][i] == gOutTex[i].unity)
            gCtx11->CopyResource((ID3D11Texture2D*)gPendingOut[slot][i], gOutTex[i].tex11.Get());
    if (gPendingAo[slot] && gAoTex.tex11 && gPendingAo[slot] == gAoTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingAo[slot], gAoTex.tex11.Get());
    gPendingAo[slot] = nullptr;
    for (int i = 0; i < kReflOut; i++)
    {
        if (gPendingRefl[slot][i] && gReflOutTex[i].tex11 && gPendingRefl[slot][i] == gReflOutTex[i].unity)
            gCtx11->CopyResource((ID3D11Texture2D*)gPendingRefl[slot][i], gReflOutTex[i].tex11.Get());
        gPendingRefl[slot][i] = nullptr;
    }
    if (gPendingAlb[slot] && gAlbTex.tex11 && gPendingAlb[slot] == gAlbTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingAlb[slot], gAlbTex.tex11.Get());
    gPendingAlb[slot] = nullptr;
    // (not collected by the lighting this frame - no sun, the lamps' rays only , or the sun's buffers were not
    // run: the light rays' wait covers its list, signalled before theirs)
    if (gPendingSunOut[slot] && gSunOutTex.tex11 && gPendingSunOut[slot] == gSunOutTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingSunOut[slot], gSunOutTex.tex11.Get());
    if (gPendingSunTint[slot] && gSunTintTex.tex11 && gPendingSunTint[slot] == gSunTintTex.unity)
        gCtx11->CopyResource((ID3D11Texture2D*)gPendingSunTint[slot], gSunTintTex.tex11.Get());
    gPendingSun[slot] = 0;
    gPendingSunOut[slot] = nullptr;
    gPendingSunTint[slot] = nullptr;
    // the riders' outputs (their list ran before this trace's signal)
    for (int x = 0; x < kExtraSets; x++)
        if (gX[x].rode[slot]) { gX[x].rode[slot] = false; ExtraCollect(x, slot); }
    gCpuSum += NowMs() - c0;
}

// The part of a set's issue before any hand-over: its frame read, its pipeline and list, its textures shared and its
// table written. False: nothing to run for it this frame.
static bool ExtraPrepare(int x, int slot, ExtraGo& g)
{
    ExtraSun& X = gX[x];
    bool refl = kXRefl[x], map = kXMap[x], light = kXLight[x];
    X.pending[slot] = 0;
    for (int i = 0; i < kXOut; i++) X.pendingOut[slot][i] = nullptr;
    ExtraParams f;
    {
        std::lock_guard<std::mutex> l(gFrameMutex);
        f = X.p[slot];
    }
    if (map) f.o = nullptr;
    if (!light) f.v = f.open = nullptr;
    // a sun set's lamp shadow rays (c[29] bit 2): their starts and a lamp list handed over (RtSetScopeLamps); the light
    // set's lamps: the list alone (RtSetScopeLight)
    bool lamp = light ? f.lampCount > 0 && !X.lampFailed
                      : !refl && !map && f.lampO && f.lampCount > 0 && (((int)(f.c[29] + 0.5f)) & 2) && !X.lampFailed;
    if (!gSceneReady || !gTlas || !gGeoBuf || (!f.o && !map && !lamp) || !f.out[0] || X.failed) return false;
    if ((refl || light) && (!f.o || !f.d)) return false;
    if ((refl && x != kXPanel || light) && (!f.out[1] || !f.out[2] || !f.out[3])) return false;
    if (light && !f.out[4]) return false;
    if (!EnsureDevices((ID3D11Resource*)f.out[0]) || !gSceneReady) return false;
    if (!EnsurePipeline()) { gStatus = RT_BUILD_FAILED; gSceneReady = 0; return false; }
    ID3D12PipelineState* pso = light ? gPso.Get() : x == kXCells ? gPsoCells.Get() : x == kXPanel ? gPsoPanel.Get() : refl ? gPsoRefl.Get() : map ? gPsoSunMap.Get() : gPsoSun.Get();
    if (!pso || (x == kXPanel ? false : refl ? gReflFailed : !light && gSunFailed)) return false;
    if (!EnsureExtraList(x)) { Log("[TraceSixRT] a command list could not be made: no ray-traced %s this session", kXName[x]); X.failed = true; return false; }
    // the outputs in use: a sun set's shadow and (bit 4 of c[29]) glass colour; a reflection set's four (the panels': one); the light set's five
    // ray ends and (unless they failed) the hit colours
    void* want[kXOut] = { f.out[0] };
    if (refl) { want[1] = f.out[1]; want[2] = f.out[2]; want[3] = f.out[3]; }
    else if (light) { for (int i = 1; i < kOut; i++) want[i] = f.out[i]; want[kOut] = X.albFailed ? nullptr : f.out[kOut]; }
    else if (!map && f.out[1] && (((int)(f.c[29] + 0.5f)) & 4) && !gTintFailed) want[1] = f.out[1];
    bool fresh = (map ? !X.out[0].tex11 : (f.o && !X.o.tex11)) || OtherTexture(X.o, f.o) || ((refl || light) && OtherTexture(X.d, f.d)) || X.atlasGen != gAtlasGen
                 || OtherTexture(X.lamp, lamp && !light ? f.lampO : nullptr) || OtherTexture(X.v, f.v) || OtherTexture(X.open, f.open);
    for (int i = 0; i < kXOut; i++) fresh = fresh || OtherTexture(X.out[i], want[i]);
    // (new textures or atlases: the set's last list, which read the table, is waited out before it is rewritten)
    if (fresh && (X.no > 0 || gFrameNo > 0))
    {
        if (!WaitIdle()) return false;   // (not done: the textures it uses are left alone)
        if (gUncollected) { Wait11(gUncollected); gUncollected = 0; }
    }
    // this set's ring slot: its last list done before ExtraRun resets its allocator
    {
        int ring0 = (int)(X.no % kRing);
        if (X.allocUsed[ring0] && !WaitFenceCpu(X.allocFence[ring0]))
        {
            GiveUp(DeviceLost() ? "Our D3D12 device was lost" : "The GPU did not finish a trace within 10 s");
            return false;
        }
    }
    bool ok = (map || !f.o || EnsureShared(X.o, f.o, false, "extra ray start")) && (!(refl || light) || EnsureShared(X.d, f.d, false, "extra ray direction"))
              && (!f.v || EnsureShared(X.v, f.v, false, "extra reuse rays")) && (!f.open || EnsureShared(X.open, f.open, false, "extra open cells"));
    for (int i = 0; i < kOut && ok; i++) if (want[i]) ok = EnsureShared(X.out[i], want[i], true, "extra ray output");
    if (!ok)
    {
        Log("[TraceSixRT] the textures could not be shared: no ray-traced %s this session", kXName[x]);
        X.failed = true;
        X.o = SharedTex{}; X.d = SharedTex{}; X.v = SharedTex{}; X.open = SharedTex{};
        for (int i = 0; i < kXOut; i++) X.out[i] = SharedTex{};
        return false;
    }
    // (the light set's hit colours: failing to share them costs only the rays' material colours)
    if (want[kOut] && !EnsureShared(X.out[kOut], want[kOut], true, "extra hit colour"))
    {
        Log("[TraceSixRT] the hit colour texture could not be shared: the %s take the voxels' colour this session", kXName[x]);
        X.albFailed = true;
        want[kOut] = nullptr;
        fresh = true;
    }
    if (!refl && !light) X.d = SharedTex{};
    if (map || !f.o) X.o = SharedTex{};
    if (!f.v) X.v = SharedTex{};
    if (!f.open) X.open = SharedTex{};
    if (lamp)
    {
        for (int i = 0; i < kRing && lamp; i++)
            if (!X.lampBuf[i])
            {
                X.lampBuf[i] = MakeBuffer(sizeof(float) * kMaxLamps * kLampFloats, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
                if (X.lampBuf[i]) Name(X.lampBuf[i].Get(), L"TraceSix scope lamps");
                else lamp = false;
            }
        if (lamp && !light && !EnsureShared(X.lamp, f.lampO, false, "scope lamp ray start")) lamp = false;
        if (!lamp)
        {
            Log("[TraceSixRT] the scope's lamp list could not be set up: no lamps in the %s this session", kXName[x]);
            X.lampFailed = true;
            fresh = true;
        }
    }
    if (!lamp || light) X.lamp = SharedTex{};
    for (int i = 0; i < kXOut; i++) if (!want[i]) X.out[i] = SharedTex{};
    if (fresh) WriteExtraDescriptors(x);
    g.f = f;
    g.refl = refl;
    g.light = light;
    g.lamp = lamp;
    g.pso = pso;
    for (int i = 0; i < kXOut; i++) g.want[i] = want[i];
    return true;
}

// its rays into the shared textures (D3D11, before the hand-over's signal)
static void ExtraCopyIn(int x, const ExtraGo& g)
{
    ExtraSun& X = gX[x];
    if (X.o.tex11 && g.f.o) gCtx11->CopyResource(X.o.tex11.Get(), (ID3D11Texture2D*)g.f.o);
    if (g.refl || g.light) gCtx11->CopyResource(X.d.tex11.Get(), (ID3D11Texture2D*)g.f.d);
    if (g.lamp && X.lamp.tex11) gCtx11->CopyResource(X.lamp.tex11.Get(), (ID3D11Texture2D*)g.f.lampO);
    if (X.v.tex11 && g.f.v) gCtx11->CopyResource(X.v.tex11.Get(), (ID3D11Texture2D*)g.f.v);
    if (X.open.tex11 && g.f.open) gCtx11->CopyResource(X.open.tex11.Get(), (ID3D11Texture2D*)g.f.open);
}

// its list recorded and run (D3D12, after the hand-over's wait); the caller signals and calls ExtraDone. Its ring slot.
static int ExtraRun(int x, const ExtraGo& g)
{
    ExtraSun& X = gX[x];
    const ExtraParams& f = g.f;
    bool refl = g.refl, light = g.light;
    ID3D12PipelineState* pso = g.pso;
    int ring = (int)(X.no % kRing);   // (its last list was waited out in ExtraPrepare)
    // the GPU time of this ring slot's last trace of the set
    if (X.allocUsed[ring])
    {
        UINT64* ts = nullptr;
        D3D12_RANGE rr = { (SIZE_T)(16 * ring), (SIZE_T)(16 * ring + 16) };
        if (SUCCEEDED(X.queryRead->Map(0, &rr, (void**)&ts)))
        {
            UINT64 a = ts[2 * ring], e = ts[2 * ring + 1];
            D3D12_RANGE none = { 0, 0 };
            X.queryRead->Unmap(0, &none);
            if (e > a && gTsFreq) { X.sum += (double)(e - a) * 1000.0 / (double)gTsFreq; X.n++; }
        }
        if (X.n >= 300)
        {
            if (20 + x < 24) gStats[20 + x] = (float)(X.sum / X.n);   // (the light set's goes to the log only)
            if (gVerbose)
            Log("[TraceSixRT] Ray-traced %s: %.3f ms of GPU time a frame it runs on average over %d frames (%ux%u rays%s%s).",
                kXName[x], X.sum / X.n, X.n, X.out[0].w, X.out[0].h, !refl && !light && X.out[1].res12 ? ", glass colour along them" : "",
                X.lamp.res12 ? ", lamp shadow rays too" : "");
            X.sum = 0.0;
            X.n = 0;
        }
    }
    float c[kConst];
    memcpy(c, f.c, sizeof(c));
    if (!gAtlasTex.res12 || !gAtlasLowTex.res12 || gMatTiles == 0) c[26] = 0.0f;
    // the lamps: the count of the list handed over (gCam.w), the list into this ring slot's buffer (its last list done:
    // ExtraPrepare); none = the lamp bits off (a sun set's: the fog map's c[11] is its row)
    if (g.lamp)
    {
        c[11] = (float)f.lampCount;
        void* lp = nullptr;
        D3D12_RANGE none = { 0, 0 };
        if (SUCCEEDED(X.lampBuf[ring]->Map(0, &none, &lp)))
        {
            memcpy(lp, f.lamps, sizeof(float) * kLampFloats * (size_t)f.lampCount);
            X.lampBuf[ring]->Unmap(0, nullptr);
        }
        else c[11] = 0.0f;
    }
    else if (light) c[11] = 0.0f;
    else if (!refl && !kXMap[x]) c[29] = (float)(((int)(c[29] + 0.5f)) & ~(2 | 8 | 16));
    // (the light set: no open cells = no cell checks, no reuse rays = none taken over)
    if (light && !X.open.res12) c[16] = 0.0f;
    if (light && !X.v.res12) c[17] = 0.0f;
    ID3D12GraphicsCommandList4* L = X.list.Get();
    X.alloc[ring]->Reset();
    L->Reset(X.alloc[ring].Get(), pso);
    MarkBegin(L, kXName[x]);
    // the light cells' rays with no main trace since their last run (VR without Ray Tracing In VR): the doors and the
    // trees' wind into the top level here (upload buffers kRing + ring: this set's ring slot, waited out in ExtraPrepare)
    if (x == kXCells)
    {
        if (X.mainAt == gMainIssues)
        {
            std::vector<std::pair<int, std::array<float, 12>>> moved;
            TakeMoved(moved);
            RefreshTop(L, kRing + ring, pso, moved);
        }
        X.mainAt = gMainIssues;
    }
    D3D12_RESOURCE_BARRIER b[16];
    int nb = 0;
    if (X.o.res12) Transition(X.o.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (refl || light) Transition(X.d.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (X.lamp.res12) Transition(X.lamp.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (X.v.res12) Transition(X.v.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (X.open.res12) Transition(X.open.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    for (int i = 0; i < kXOut; i++) if (X.out[i].res12) Transition(X.out[i].res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, b[nb++]);
    if (gAtlasTex.res12) Transition(gAtlasTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    if (gAtlasLowTex.res12) Transition(gAtlasLowTex.res12.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, b[nb++]);
    L->ResourceBarrier(nb, b);
    ID3D12DescriptorHeap* heaps[] = { gHeap.Get() };
    L->SetDescriptorHeaps(1, heaps);
    L->SetComputeRootSignature(gRoot.Get());
    L->SetComputeRootShaderResourceView(0, gTlas->GetGPUVirtualAddress());
    D3D12_GPU_DESCRIPTOR_HANDLE tbl = gHeap->GetGPUDescriptorHandleForHeapStart();
    tbl.ptr += (UINT64)(1 + x) * kTable * gHeapStep;
    L->SetComputeRootDescriptorTable(1, tbl);
    L->SetComputeRootShaderResourceView(2, gGeoBuf->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(3, gIdx->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(4, gPos->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(5, (g.lamp ? X.lampBuf[ring] : gLampBuf[0])->GetGPUVirtualAddress());   // (no lamp rays: never read)
    L->SetComputeRoot32BitConstants(6, kConst, c, 0);
    L->SetComputeRootShaderResourceView(7, (gTileBuf ? gTileBuf : gGeoBuf)->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(8, (gUV ? gUV : gPos)->GetGPUVirtualAddress());
    L->SetComputeRootShaderResourceView(9, (gCol ? gCol : gPos)->GetGPUVirtualAddress());
    BindDynamic(L);
    BindGlass(L);
    Mark(L, "its rays");
    L->EndQuery(X.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 2 * ring);
    // (the light set with "Half-Rate Tracing", c[18]: this frame's half of the checkerboard, as the main trace)
    UINT gx = light && c[18] > 0.5f ? (X.out[0].w + 1) / 2 : X.out[0].w;
    L->Dispatch((gx + 7) / 8, (X.out[0].h + 7) / 8, 1);
    L->EndQuery(X.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 2 * ring + 1);
    L->ResolveQueryData(X.queries.Get(), D3D12_QUERY_TYPE_TIMESTAMP, 2 * ring, 2, X.queryRead.Get(), 16 * ring);
    nb = 0;
    if (X.o.res12) Transition(X.o.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (refl || light) Transition(X.d.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (X.lamp.res12) Transition(X.lamp.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (X.v.res12) Transition(X.v.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (X.open.res12) Transition(X.open.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    for (int i = 0; i < kXOut; i++) if (X.out[i].res12) Transition(X.out[i].res12.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (gAtlasTex.res12) Transition(gAtlasTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    if (gAtlasLowTex.res12) Transition(gAtlasLowTex.res12.Get(), D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_COMMON, b[nb++]);
    L->ResourceBarrier(nb, b);
    MarkEnd(L);
    L->Close();
    ID3D12CommandList* ls[] = { L };
    gCompute->ExecuteCommandLists(1, ls);
    return ring;
}

static void ExtraDone(int x, int slot, int ring, UINT64 done, const ExtraGo& g)
{
    ExtraSun& X = gX[x];
    X.allocFence[ring] = done;
    X.allocUsed[ring] = true;
    X.no++;
    X.pending[slot] = done;
    for (int i = 0; i < kXOut; i++) X.pendingOut[slot][i] = g.want[i];
}

// A set's rays (its issue
// event): handed over, its kernel (CSSun or CSRefl) on the set's own list and table. As Issue: a trace still uncollected is waited
// for before D3D11 signals (the fence they share only rises), and this one is left as the uncollected one until ExtraCollect.
static void ExtraIssue(int x, int slot)
{
    slot &= kSlots - 1;
    gX[x].rode[slot] = false;
    ExtraGo g;
    if (!ExtraPrepare(x, slot, g)) return;
    if (gUncollected) { Wait11(gUncollected); gUncollected = 0; }
    ExtraCopyIn(x, g);
    UINT64 handoff = ++gFenceValue;
    Signal11(handoff);
    gCtx11->Flush();
    gCompute->Wait(gFence12.Get(), handoff);
    int ring = ExtraRun(x, g);
    UINT64 done = ++gFenceValue;
    Signal12(done);
    MarkSent(done);
    ExtraDone(x, slot, ring, done, g);
    gUncollected = done;
}

// A set's collect event: D3D11 waits for its list, then its outputs go into the Unity textures.
// Nothing started for this slot: nothing to do.
static void ExtraCollect(int x, int slot)
{
    ExtraSun& X = gX[x];
    slot &= kSlots - 1;
    UINT64 d = X.pending[slot];
    if (!d || !gCtx11_4 || !gFence11) return;
    X.pending[slot] = 0;
    Wait11(d);
    if (gUncollected == d) gUncollected = 0;
    for (int i = 0; i < kXOut; i++)
    {
        if (X.pendingOut[slot][i] && X.out[i].tex11 && X.pendingOut[slot][i] == X.out[i].unity)
            gCtx11->CopyResource((ID3D11Texture2D*)X.pendingOut[slot][i], X.out[i].tex11.Get());
        X.pendingOut[slot][i] = nullptr;
    }
}

static void ReleaseAll()
{
    if (!WaitIdle()) return;   // (the GPU is not done with it: left alone, not freed under it)
    DropScene();
    DropTextures();
    gUncollected = 0;
    gTraceSum = gTraceMax = gCpuSum = 0.0;
    gTraceN = gCpuN = 0;
    if (gStatus == RT_READY) gStatus = RT_NONE;
}

// "Log Character Meshes": can this driver share a BUFFER between the D3D12 side and D3D11 (made on D3D12 as
// shared, opened on D3D11 - as the textures are)? The characters' skinned vertices would cross that way each frame;
// else through a texture. Also an R32_UINT texture, the fallback that keeps full precision. On the render thread (event 40).
static void ProbeShareBuffer()
{
    if (!g12 || !g11_1) { Log("[TraceSixRT] Buffer sharing: the devices are not up yet (it needs a raid with Trace Rays on)."); return; }
    std::string res;
    char why[220];
    D3D12_HEAP_PROPERTIES hp = {};
    hp.Type = D3D12_HEAP_TYPE_DEFAULT;
    D3D12_RESOURCE_FLAGS combos[] = { D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS };
    for (D3D12_RESOURCE_FLAGS c : combos)
    {
        D3D12_RESOURCE_DESC rd = {};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        rd.Width = 1u << 20;
        rd.Height = 1;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT_UNKNOWN;
        rd.SampleDesc = {1, 0};
        rd.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        rd.Flags = c;
        ComPtr<ID3D12Resource> r;
        HRESULT hr = g12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r));
        if (FAILED(hr)) { snprintf(why, sizeof(why), "buffer, flags 0x%x: D3D12 create FAILED (0x%08lX); ", (unsigned)c, (unsigned long)hr); res += why; continue; }
        HANDLE h = nullptr;
        hr = g12->CreateSharedHandle(r.Get(), nullptr, GENERIC_ALL, nullptr, &h);
        if (FAILED(hr)) { snprintf(why, sizeof(why), "buffer, flags 0x%x: shared handle FAILED (0x%08lX); ", (unsigned)c, (unsigned long)hr); res += why; continue; }
        ComPtr<ID3D11Buffer> b;
        hr = g11_1->OpenSharedResource1(h, IID_PPV_ARGS(&b));
        CloseHandle(h);
        if (FAILED(hr)) { snprintf(why, sizeof(why), "buffer, flags 0x%x: D3D11 open FAILED (0x%08lX); ", (unsigned)c, (unsigned long)hr); res += why; continue; }
        D3D11_BUFFER_DESC bd = {};
        b->GetDesc(&bd);
        snprintf(why, sizeof(why), "buffer, flags 0x%x: SHARED (D3D11 sees %u bytes, bind 0x%x, misc 0x%x); ", (unsigned)c, bd.ByteWidth, bd.BindFlags, bd.MiscFlags);
        res += why;
    }
    {
        D3D12_RESOURCE_DESC rd = {};
        rd.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        rd.Width = 1024;
        rd.Height = 64;
        rd.DepthOrArraySize = 1;
        rd.MipLevels = 1;
        rd.Format = DXGI_FORMAT_R32_UINT;
        rd.SampleDesc = {1, 0};
        rd.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        ComPtr<ID3D12Resource> r;
        HRESULT hr = g12->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_SHARED, &rd, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&r));
        HANDLE h = nullptr;
        if (SUCCEEDED(hr)) hr = g12->CreateSharedHandle(r.Get(), nullptr, GENERIC_ALL, nullptr, &h);
        ComPtr<ID3D11Texture2D> t;
        if (SUCCEEDED(hr)) { hr = g11_1->OpenSharedResource1(h, IID_PPV_ARGS(&t)); CloseHandle(h); }
        snprintf(why, sizeof(why), "R32_UINT texture: %s (0x%08lX).", SUCCEEDED(hr) ? "SHARED" : "FAILED", (unsigned long)hr);
        res += why;
    }
    Log("[TraceSixRT] Buffer sharing: %s", res.c_str());
}

static void SceneReport()
{
    int slots = 0;
    for (const WindSlot& w : gWindSlot) if (w.inst >= 0) slots++;
    ReportLine("[TraceSixRT] Scene: %d placed, %d refreshes of its top level, %d bent tree(s), %d character mesh(es) held, %llu traces sent; broken shapes kept out: %d placed, %d corner(s), %d part(s).",
               (int)gStats[2], gRefreshes, slots, (int)gDynMeshes.size(), (unsigned long long)gFrameNo, gShapesOut.load(), gCornersMended, gPartsOut);
}

//--- exports ------------------------------------------------------------------------------------------
// The work under a structured-exception guard: a fault in a driver call turns the test off instead of taking
// the game down. (Its own function: __try cannot share one with C++ objects that need unwinding.)
static void Guarded(int eventId)
{
    __try
    {
        if (eventId == 1) BuildScene();
        else if (eventId == 3) ReleaseAll();
        else if (eventId >= 16 && eventId < 16 + kSlots) Issue(eventId - 16);
        else if (eventId >= 20 && eventId < 20 + kSlots) Collect(eventId - 20);
        else if (eventId >= 24 && eventId < 24 + kSlots) CollectSun(eventId - 24);
        else if (eventId >= 28 && eventId < 28 + kSlots) ExtraIssue(0, eventId - 28);
        else if (eventId >= 32 && eventId < 32 + kSlots) ExtraCollect(0, eventId - 32);
        else if (eventId >= 44 && eventId < 44 + kSlots) ExtraIssue(1, eventId - 44);   // the glass's sun rays
        else if (eventId >= 48 && eventId < 48 + kSlots) ExtraCollect(1, eventId - 48);
        else if (eventId >= 52 && eventId < 52 + kSlots) ExtraIssue(2, eventId - 52);   // ... in the scope
        else if (eventId >= 56 && eventId < 56 + kSlots) ExtraCollect(2, eventId - 56);
        else if (eventId >= 60 && eventId < 60 + kSlots) ExtraIssue(3, eventId - 60);   // the light cells' rays
        else if (eventId >= 64 && eventId < 64 + kSlots) ExtraCollect(3, eventId - 64);
        else if (eventId >= 68 && eventId < 68 + kSlots) DynTake(eventId - 68);   // the characters
        else if (eventId >= 72 && eventId < 72 + kSlots) ExtraIssue(kXScopeLight, eventId - 72);   // the scope's light rays
        else if (eventId >= 76 && eventId < 76 + kSlots) ExtraCollect(kXScopeLight, eventId - 76);
        else if (eventId >= 80 && eventId < 80 + kSlots) ExtraIssue(kXPanel, eventId - 80);   // the panels' shadow rays
        else if (eventId >= 84 && eventId < 84 + kSlots) ExtraCollect(kXPanel, eventId - 84);
        else if (eventId == 40) ProbeShareBuffer();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        gStatus = RT_CRASHED;
        gSceneReady = 0;
    }
}

static void __stdcall OnRenderEvent(int eventId)
{
    std::lock_guard<std::recursive_mutex> l(gRender);
    if (gStatus == RT_CRASHED) return;
    // our device lost: nothing more sent to it, and D3D11 no longer waits on its fence (Collect) - a wait for a value a
    // lost device never reaches would hold the game's GPU queue for good
    if (DeviceLost()) { GiveUp("Our D3D12 device was lost"); return; }
    Guarded(eventId);
    if (gStatus == RT_CRASHED && !gGaveUp) Log("[TraceSixRT] a fault in event %d: the ray tracing test is off until the game restarts", eventId);
}

RT_EXPORT void* RtGetRenderEventFunc() { return (void*)&OnRenderEvent; }
// What the C# side must match (GiRt.ApiVersion): raised whenever an export's arguments or an event's meaning change.
// An older DLL has no such export: GiRt finds that and leaves the ray tracing off.
// (SPT50 is set by build.bat for the DLL of that version, which has GISixReadback.h's exports too)
#ifdef SPT50
RT_EXPORT int RtApiVersion() { return 38; }
#else
RT_EXPORT int RtApiVersion() { return 37; }
#endif
// 1: the looks for glass go through the whole map's top level instead of the glass's own (SixBench's comparison)
RT_EXPORT void RtGlassWhole(int on) { gGlassWhole.store(on); }
RT_EXPORT void RtSetVerbose(int on) { gVerbose = on; }

// "Trace Non-Static Objects". The character meshes' epoch: raised when they are dropped (a new scene, the raid's end):
// C# hands them over again.
RT_EXPORT int RtDynEpoch() { return gDynEpoch; }
// A character mesh, once (an id already held is left as it is): Unity's native buffers (ID3D11Buffer*), read back by the
// traces after it. vb null = skinned (its positions come every frame, packed); else rigid, its positions at posOffset in
// each stride-byte vertex (posFormat 0 = float3, 1 = half). subs: 3 ints each (indexStart, indexCount, baseVertex).
// uvVb: the first texture coordinates' buffer (null = none; the positions' buffer itself for a rigid mesh that
// holds both), uvFormat 1 = float2, 2 = half2, 3 = unorm16 x 2.
RT_EXPORT void RtDynMesh(int id, void* vb, int stride, int posOffset, int posFormat, void* ib, int index32, int vertexCount, const int* subs, int subCount,
                         void* uvVb, int uvStride, int uvOffset, int uvFormat)
{
    std::lock_guard<std::mutex> l(gDynMutex);
    if (gDynMeshes.count(id)) return;
    DynMesh& m = gDynMeshes[id];
    m.vb11 = (ID3D11Buffer*)vb;
    m.ib11 = (ID3D11Buffer*)ib;
    m.rigid = vb != nullptr;
    m.stride = stride; m.posOffset = posOffset; m.posFormat = posFormat; m.index32 = index32 ? 1 : 0; m.vertexCount = vertexCount;
    if (subs && subCount > 0) m.subs.assign(subs, subs + 3 * (size_t)subCount);
    if (uvVb && uvFormat >= 1 && uvFormat <= 3)
    {
        m.uvInVb = m.rigid && uvVb == vb;
        if (!m.uvInVb) m.uv11 = (ID3D11Buffer*)uvVb;
        m.uvStride = uvStride; m.uvOffset = uvOffset; m.uvFormat = uvFormat;
    }
}
// A frame's characters, into a slot that event 68 + slot hands to the traces after it.
// tex: the packed skinned positions (R32F, 3072 wide: vertex i at row i / 1024, texels 3 (i % 1024) + 0..2; null = none),
// verts: how many. ints: characters,
// rigid parts; per character: own, parts, per part: mesh id, first vertex in tex, vertices, n, n materials (one per
// submesh); per rigid part: mesh id, own, mirrored, n, n materials. A material: 4 ints - RGBA8 average colour, tile (-1 none),
// the texture's tiling and offset (two halves each). floats: 12 per rigid part (rows 0-2 of its object-to-world), then 4 per
// character (its bounding sphere: centre, radius).
// atlas: the tiles (RGBA8, tile px a side, its width a multiple of tile), atlasGen raised when tiles were drawn.
RT_EXPORT void RtSetDynamic(int slot, void* tex, int verts, const int* ints, int intCount, const float* floats, int floatCount,
                            void* atlas, int atlasGen, int tile)
{
    std::lock_guard<std::mutex> l(gDynMutex);
    DynFrameIn& s = gDynSlots[slot & (kSlots - 1)];
    s.set = true;
    s.atlas = atlas;
    s.atlasGen = atlasGen;
    s.tile = tile;
    s.tex = tex;
    s.verts = verts;
    if (ints && intCount > 0) s.ints.assign(ints, ints + intCount); else s.ints.clear();
    if (floats && floatCount > 0) s.floats.assign(floats, floats + floatCount); else s.floats.clear();
}

// Placed instances that moved (doors): C#'s instance indices (as RtSetScene took them) and 12 floats each (rows 0-2 of
// the object-to-world matrix). Applied by the next trace (a later one for the same index wins).
RT_EXPORT void RtUpdateInstances(int count, const int* index, const float* mats)
{
    std::lock_guard<std::mutex> l(gInstMutex);
    for (int i = 0; i < count; i++)
    {
        std::array<float, 12> m;
        memcpy(m.data(), mats + 12 * (size_t)i, sizeof(float) * 12);
        auto at = gInstPendingAt.find(index[i]);
        if (at != gInstPendingAt.end()) gInstPending[at->second].second = m;
        else { gInstPendingAt[index[i]] = gInstPending.size(); gInstPending.emplace_back(index[i], m); }
    }
}
RT_EXPORT int RtStatus() { return gStatus; }
RT_EXPORT int RtSceneReady() { return gSceneReady; }

// The scene, for event 1 (copied here). subs: 4 ints each (indexStart, indexCount, baseVertex, flags); instMat: 12
// floats each (rows 0-2 of the object-to-world matrix); instFlags: 1 = part of a lamp's own fixture, 2 = keeps the game's sun
// shadow (RayTracedWorld), 4 = a tree among those .
// The scene's material variants, before RtSetScene (see gVarMeshIn).
RT_EXPORT void RtSetVariants(const int* varMesh, const int* varFirst, int varCount, const int* varTiles, int tileCount, const int* instVar, int instCount)
{
    std::lock_guard<std::mutex> l(gSceneMutex);
    gVarMeshIn.assign(varMesh, varMesh + (varCount > 0 ? varCount : 0));
    gVarFirstIn.assign(varFirst, varFirst + (varCount > 0 ? varCount : 0));
    gVarTilesIn.assign(varTiles, varTiles + (tileCount > 0 ? tileCount : 0));
    gInstVarIn.assign(instVar, instVar + (instCount > 0 ? instCount : 0));
}

// Before RtSetScene: the swaying trees' meshes the wind bends, kWindDesc ints each (the mesh; its normal, uv0, uv1, uv2
// and colour: offset in its position stream, format (0 none, 1 float32, 2 float16, 3 unorm8, 4 unorm16, 5 snorm8, 6 snorm16)
// and dimension; its first entry in kinds), and each listed submesh's kind (0 branch, 1 frond, 2 leaf).
RT_EXPORT void RtSetWindMeshes(const int* desc, int descInts, const int* kinds, int kindCount)
{
    std::lock_guard<std::mutex> l(gSceneMutex);
    if (desc && descInts > 0) gWindDescIn.assign(desc, desc + descInts); else gWindDescIn.clear();
    if (kinds && kindCount > 0) gWindKindsIn.assign(kinds, kinds + kindCount); else gWindKindsIn.clear();
}

// A wind frame, for the next trace: per slot its tree (C#'s instance index, -1 none) and that one's record
// (kWindRows x 4 floats, GISixRTWind.hlsl). A slot past count, or -1, gives its tree back its own bottom level.
RT_EXPORT void RtSetTreeWind(int count, const int* inst, const float* recs)
{
    std::lock_guard<std::mutex> l(gWindMutex);
    if (inst && recs && count > 0) { gWindInstIn.assign(inst, inst + count); gWindRecIn.assign(recs, recs + (size_t)count * kWindRows * 4); }
    else { gWindInstIn.clear(); gWindRecIn.clear(); }
    gWindIn = true;
}

RT_EXPORT void RtSetScene(const MeshDesc* meshes, int meshCount, const int* subs, int subCount, const int* instMesh, const float* instMat, const int* instFlags, int instCount)
{
    std::lock_guard<std::mutex> l(gSceneMutex);
    gMeshIn.assign(meshes, meshes + meshCount);
    gSubIn.resize(subCount);
    if (subCount > 0) memcpy(gSubIn.data(), subs, sizeof(SubDesc) * subCount);
    gInstMeshIn.assign(instMesh, instMesh + instCount);
    gInstMatIn.assign(instMat, instMat + 12 * (size_t)instCount);
    gInstFlagsIn.assign(instFlags, instFlags + instCount);
}

// A frame's textures (Unity's native pointers: rays' starts, their directions, the reuse rays' ends (null = none),
// which cells hold light (null = no cell reads checked), and the 5 outputs: the hit, the second bounce, the two lamp picks, the cell read), the
// shader's constants (20 floats) and the lamps (64 x 16 floats: pos, dir, col, up), for events 16 / 20 + slot.
RT_EXPORT void RtSetFrame(int slot, void* rayO, void* rayD, void* rayV, void* open, void* const* outs, const float* c, const float* lamps)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    FrameParams& f = gFrame[slot & (kSlots - 1)];
    f.rayO = rayO; f.rayD = rayD; f.rayV = rayV; f.open = open;
    for (int i = 0; i < kOut; i++) f.out[i] = outs[i];
    memcpy(f.c, c, sizeof(f.c));
    memcpy(f.lamps, lamps, sizeof(f.lamps));
}

// A frame's ray-traced ambient occlusion: the AO rays' starts and normals (the RTAORAYS pass) and where the AO
// goes, for the same slot's events (null = none: no AO traced). Its switch, radius and rays are constants 21-23.
RT_EXPORT void RtSetAo(int slot, void* aoO, void* aoN, void* ao)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    FrameParams& f = gFrame[slot & (kSlots - 1)];
    f.aoO = aoO; f.aoN = aoN; f.ao = ao;
}

// A frame's reflection rays (SSRSix's: their starts and directions) and where their ends go (the hit, the lamp,
// the cell), for the same slot's events (null = none).
RT_EXPORT void RtSetRefl(int slot, void* reflO, void* reflD, void* hit, void* pick, void* cell, void* col)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    FrameParams& f = gFrame[slot & (kSlots - 1)];
    f.reflO = reflO; f.reflD = reflD;
    f.reflOut[0] = hit; f.reflOut[1] = pick; f.reflOut[2] = cell; f.reflOut[3] = col;
}

// A frame's light-ray hit colours out, and the sun's rays in and its shadow out (null = none), for the same
// slot's events (the sun's collected by 24 + slot). The sun's switch and half-angle are constants 29 / 28.
RT_EXPORT void RtSetExtra(int slot, void* alb, void* sunO, void* sunOut, void* lampO, void* sunTint)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    FrameParams& f = gFrame[slot & (kSlots - 1)];
    f.alb = alb; f.sunO = sunO; f.sunOut = sunOut; f.lampO = lampO; f.sunTint = sunTint;
}

// A frame's scope sun rays (GiRtScope): its ray starts in, its shadow and glass colour out (null = none), and the
// constants CSSun runs with (32 floats, the scope camera's), for events 28 / 32 + slot.
// The same for any extra set: 0 the scope's sun (events 28 / 32), 1 the main picture's glass (44 / 48), 2 the scope's
// glass (52 / 56).
RT_EXPORT void RtSetExtraSun(int set, int slot, void* sunO, void* sunOut, void* sunTint, const float* c)
{
    if (set < 0 || set >= kExtraSets || kXRefl[set] || kXLight[set]) return;
    std::lock_guard<std::mutex> l(gFrameMutex);
    ExtraParams& f = gX[set].p[slot & (kSlots - 1)];
    f.o = sunO; f.d = nullptr; f.out[0] = sunOut; f.out[1] = sunTint; f.out[2] = f.out[3] = nullptr;
    memcpy(f.c, c, sizeof(f.c));
}
// A reflection set's frame (3 = the light cells' rays, events 60 / 64): its rays' starts (xyz less gCam, w = 1) and
// directions (w = how far), its hit, lamp, cell and colour out (as ReflectSix's: RtSetRefl), CSRefl's constants.
// 5 = the panels' shadow rays (events 80 / 84): the hit alone (x = 1 gets there, 0 blocked).
RT_EXPORT void RtSetExtraRefl(int set, int slot, void* o, void* d, void* hit, void* pick, void* cell, void* col, const float* c)
{
    if (set < 0 || set >= kExtraSets || !kXRefl[set]) return;
    std::lock_guard<std::mutex> l(gFrameMutex);
    ExtraParams& f = gX[set].p[slot & (kSlots - 1)];
    f.o = o; f.d = d; f.out[0] = hit; f.out[1] = pick; f.out[2] = cell; f.out[3] = col;
    memcpy(f.c, c, sizeof(f.c));
}
RT_EXPORT void RtSetScope(int slot, void* sunO, void* sunOut, void* sunTint, const float* c) { RtSetExtraSun(0, slot, sunO, sunOut, sunTint, c); }
// The scope's lamp shadow rays for the same slot's events (GiRtScope; null / 0 lamps = none): their starts (RTLAMPRAYS at
// the scope's size) and the lamp list its shaders hold now (count x kLampFloats floats, GiLamps.PackShown). With c[29] bit 2.
RT_EXPORT void RtSetScopeLamps(int slot, void* lampO, const float* lamps, int count)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    ExtraParams& f = gX[0].p[slot & (kSlots - 1)];
    count = lamps ? (count < 0 ? 0 : (count > kMaxLamps ? kMaxLamps : count)) : 0;
    f.lampO = count > 0 ? lampO : nullptr;
    f.lampCount = count;
    if (count > 0) memcpy(f.lamps, lamps, sizeof(float) * kLampFloats * (size_t)count);
}
// "Ray-Traced Light In Scopes" (GiRtCamera on the scope camera), for events 72 / 76 + slot: the scope's light rays in (starts,
// directions, the reuse rays' ends, the open cells; null = none of the last two), its outputs (hit, bounce, pick, pick2, cell as
// RtSetFrame's; then the hit colours, null = none), CSMain's constants (the scope camera's) and the lamp list its shaders hold
// (count x kLampFloats floats; 0 = none). Null starts = nothing traced for the slot.
RT_EXPORT void RtSetScopeLight(int slot, void* rayO, void* rayD, void* rayV, void* open, void* const* outs, const float* c, const float* lamps, int count)
{
    std::lock_guard<std::mutex> l(gFrameMutex);
    ExtraParams& f = gX[kXScopeLight].p[slot & (kSlots - 1)];
    f.o = rayO; f.d = rayD; f.v = rayV; f.open = open;
    for (int i = 0; i < kXOut; i++) f.out[i] = outs ? outs[i] : nullptr;
    if (c) memcpy(f.c, c, sizeof(f.c));
    count = lamps ? (count < 0 ? 0 : (count > kMaxLamps ? kMaxLamps : count)) : 0;
    f.lampO = nullptr;
    f.lampCount = count;
    if (count > 0) memcpy(f.lamps, lamps, sizeof(float) * kLampFloats * (size_t)count);
}
// Whether a set's rays for this slot ride the main trace's hand-over (events 16 / 20 + slot) instead of their own -
// set every frame by GiGlassSun (1 when GiRtCamera placed them in its own buffer, 0 otherwise).
RT_EXPORT void RtSetExtraRide(int set, int slot, int ride)
{
    if (set < 0 || set >= kExtraSets) return;
    std::lock_guard<std::mutex> l(gFrameMutex);
    gXRide[set][slot & (kSlots - 1)] = ride;
}

// The materials for the next scene build (event 1): the atlas and its eighth-size copy (Unity's native texture
// pointers; read once, at the build), the tile size and tiles a row, and kTileFloats a tile (tiling / offset; cutoff,
// alpha-tested, painted, glass; its glow's tile (-1 none), the glow's strength, 0, 0).
RT_EXPORT void RtSetMaterials(void* atlas, void* atlasLow, int tileSize, int cols, const float* tiles, int tileCount)
{
    std::lock_guard<std::mutex> l(gSceneMutex);
    gMatAtlasIn = atlas; gMatAtlasLowIn = atlasLow; gMatTileIn = tileSize; gMatColsIn = cols;
    gMatTilesIn.assign(tiles, tiles + kTileFloats * (size_t)(tileCount > 0 ? tileCount : 0));
}

RT_EXPORT int RtGetStats(float* out, int n)
{
    int k = n < 24 ? n : 24;
    memcpy(out, gStats, k * sizeof(float));
    return k;
}

RT_EXPORT int RtPopLog(char* buf, int cap)
{
    std::lock_guard<std::mutex> l(gLogMutex);
    if (gLogLines.empty() || !buf || cap <= 0) return 0;
    const std::string& s = gLogLines.front();
    int n = (int)s.size() < cap - 1 ? (int)s.size() : cap - 1;
    memcpy(buf, s.c_str(), n);
    buf[n] = 0;
    gLogLines.pop_front();
    return n;
}

#include "GISixRTTimer.h"   // "Log GPU Time": timestamps on the game's own device
#ifdef SPT50
#include "GISixReadback.h"   // textures and buffers read back without waiting for the GPU
#endif
