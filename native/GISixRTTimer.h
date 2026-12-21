// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
// Licensed under the GNU General Public License version 3, WITHOUT ANY WARRANTY. See LICENSE.txt.

// "Log GPU Time" (GiGpuTimer.cs): D3D11 timestamps on the game's own device, written by plugin events on its render thread
// (OnTimerEvent), independent of the ray tracing's D3D12 side. Event 0 = a frame boundary (the end of one frame's slot, the
// start of the next: every mark falls in some slot); 1 + 2 s / 2 + 2 s = section s begins / ends. A section may run more than
// once a frame (each eye, in VR). Slots in a ring, read back a few frames late without a flush; C# takes the sums.
// Included at the end of GISixRT.cpp.

namespace gputimer
{
constexpr int kRing = 8, kSections = 64, kRuns = 8;

struct Slot
{
    ComPtr<ID3D11Query> disjoint;
    ComPtr<ID3D11Query> ts[kSections][kRuns][2];
    int begun[kSections], ended[kSections];
    bool open, closed;
};

static Slot gSlots[kRing];
static int gCur = -1, gNext = 0;
static ComPtr<ID3D11Device> gDev;
static ComPtr<ID3D11DeviceContext> gCtx;
static std::atomic<int> gReady{0}, gOn{0};
static std::mutex gSumMutex;
static double gSum[kSections];
static int gRuns[kSections], gFrames, gDropped, gOverflow;

static ID3D11Query* Query(ComPtr<ID3D11Query>& q, D3D11_QUERY kind)
{
    if (!q)
    {
        D3D11_QUERY_DESC d = { kind, 0 };
        if (FAILED(gDev->CreateQuery(&d, &q))) return nullptr;
    }
    return q.Get();
}

static void Clear(Slot& s)
{
    memset(s.begun, 0, sizeof(s.begun));
    memset(s.ended, 0, sizeof(s.ended));
    s.open = s.closed = false;
}

// A closed slot's results, if the GPU has them: true = done with it (read or thrown away).
static bool Collect(Slot& s)
{
    D3D11_QUERY_DATA_TIMESTAMP_DISJOINT dj;
    if (gCtx->GetData(s.disjoint.Get(), &dj, sizeof(dj), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
    if (dj.Disjoint || dj.Frequency == 0)
    {
        std::lock_guard<std::mutex> l(gSumMutex);
        gDropped++;
        Clear(s);
        return true;
    }
    double ms[kSections] = {};
    int runs[kSections] = {};
    for (int i = 0; i < kSections; i++)
    {
        int n = s.begun[i] < s.ended[i] ? s.begun[i] : s.ended[i];
        for (int r = 0; r < n; r++)
        {
            UINT64 a = 0, b = 0;
            if (gCtx->GetData(s.ts[i][r][0].Get(), &a, sizeof(a), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
            if (gCtx->GetData(s.ts[i][r][1].Get(), &b, sizeof(b), D3D11_ASYNC_GETDATA_DONOTFLUSH) != S_OK) return false;
            if (b >= a) ms[i] += (double)(b - a) * 1000.0 / (double)dj.Frequency;
            runs[i]++;
        }
    }
    std::lock_guard<std::mutex> l(gSumMutex);
    for (int i = 0; i < kSections; i++) { gSum[i] += ms[i]; gRuns[i] += runs[i]; }
    gFrames++;
    Clear(s);
    return true;
}

static void Boundary()
{
    if (gCur >= 0)
    {
        Slot& s = gSlots[gCur];
        gCtx->End(s.disjoint.Get());
        s.open = false;
        s.closed = true;
        gCur = -1;
    }
    for (int k = 0; k < kRing; k++)
    {
        Slot& s = gSlots[(gNext + k) % kRing];
        if (s.closed && !Collect(s)) break;   // oldest first; a later one is not ready either
    }
    if (!gOn.load()) return;
    Slot& s = gSlots[gNext];
    if (s.closed && !Collect(s))
    {
        std::lock_guard<std::mutex> l(gSumMutex);
        gOverflow++;   // the GPU is more than a ring behind: this one's results dropped
        Clear(s);
    }
    if (!Query(s.disjoint, D3D11_QUERY_TIMESTAMP_DISJOINT)) return;
    Clear(s);
    gCtx->Begin(s.disjoint.Get());
    s.open = true;
    gCur = gNext;
    gNext = (gNext + 1) % kRing;
}

static void __stdcall OnTimerEvent(int eventId)
{
    if (!gReady.load()) return;
    if (eventId == 0) { Boundary(); return; }
    if (gCur < 0) return;
    int sec = (eventId - 1) >> 1;
    bool end = ((eventId - 1) & 1) != 0;
    if (sec < 0 || sec >= kSections) return;
    Slot& s = gSlots[gCur];
    if (!end)
    {
        int r = s.begun[sec];
        if (r != s.ended[sec] || r >= kRuns) return;   // a begin without its end, or past the runs kept
        ID3D11Query* q = Query(s.ts[sec][r][0], D3D11_QUERY_TIMESTAMP);
        if (!q) return;
        gCtx->End(q);
        s.begun[sec] = r + 1;
    }
    else
    {
        int r = s.ended[sec];
        if (r + 1 != s.begun[sec]) return;   // no begin open
        ID3D11Query* q = Query(s.ts[sec][r][1], D3D11_QUERY_TIMESTAMP);
        if (!q) return;
        gCtx->End(q);
        s.ended[sec] = r + 1;
    }
}
}   // namespace gputimer

RT_EXPORT void* RtTimerEventFunc() { return (void*)&gputimer::OnTimerEvent; }

// The game's device, from any of its resources (a texture's native pointer). Main thread, once; 1 = ready.
RT_EXPORT int RtTimerSetup(void* anyUnityResource)
{
    if (gputimer::gReady.load()) return 1;
    if (!anyUnityResource) return 0;
    ComPtr<ID3D11Device> dev;
    ((ID3D11Resource*)anyUnityResource)->GetDevice(&dev);
    if (!dev) return 0;
    gputimer::gDev = dev;
    dev->GetImmediateContext(&gputimer::gCtx);
    if (!gputimer::gCtx) return 0;
    gputimer::gReady.store(1);
    return 1;
}

RT_EXPORT void RtTimerOn(int on) { gputimer::gOn.store(on ? 1 : 0); }

// The sums since the last read (ms and runs per section, n of them), then cleared. Returns the frames they cover;
// dropped = frames thrown away (disjoint: the GPU's clock changed) or lost (the GPU more than a ring behind).
RT_EXPORT int RtTimerRead(double* ms, int* runs, int n, int* dropped)
{
    std::lock_guard<std::mutex> l(gputimer::gSumMutex);
    if (n > gputimer::kSections) n = gputimer::kSections;
    for (int i = 0; i < n; i++) { ms[i] = gputimer::gSum[i]; runs[i] = gputimer::gRuns[i]; }
    int frames = gputimer::gFrames;
    if (dropped) *dropped = gputimer::gDropped + gputimer::gOverflow;
    memset(gputimer::gSum, 0, sizeof(gputimer::gSum));
    memset(gputimer::gRuns, 0, sizeof(gputimer::gRuns));
    gputimer::gFrames = gputimer::gDropped = gputimer::gOverflow = 0;
    return frames;
}
