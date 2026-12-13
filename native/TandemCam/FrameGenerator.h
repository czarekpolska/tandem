#pragma once

// Tandem: klatki nie są rysowane tutaj, tylko czytane z pamięci współdzielonej,
// do której pisze Tandem.exe (obraz z iPhone'a albo ekran zastępczy).
// Układ pamięci MUSI zgadzać się z windows/Tandem.Windows/VirtualCamera.cs.

#define TANDEM_WIDTH 1920
#define TANDEM_HEIGHT 1080
#define TANDEM_FPS 30
#define TANDEM_MAPPING_NAME L"Global\\TandemCameraFrames"
#define TANDEM_MAGIC 0x4D43444E // "NDCM"
#define TANDEM_HEADER_SIZE 4096
#define TANDEM_FRAME_SIZE (TANDEM_WIDTH * TANDEM_HEIGHT * 3 / 2)
#define TANDEM_MAPPING_SIZE (TANDEM_HEADER_SIZE + 2 * TANDEM_FRAME_SIZE)
#define TANDEM_STALE_MS 3000

#pragma pack(push, 8)
struct TandemFrameHeader
{
	UINT32 magic;
	UINT32 version;
	UINT32 width;
	UINT32 height;
	volatile LONG64 consumerTick; // GetTickCount64 ostatniej klatki pobranej przez aplikację (Zoom, Kamera...)
	volatile LONG64 producerTick; // GetTickCount64 ostatniej klatki zapisanej przez Tandem.exe
	volatile LONG frameSeq;       // licznik klatek od Tandem.exe
	volatile LONG readySlot;      // 0/1: który bufor jest gotowy do odczytu
};
#pragma pack(pop)

class FrameGenerator
{
	HANDLE _mapping;
	BYTE* _view;
	ULONGLONG _frame;

	HRESULT EnsureMapping();

public:
	FrameGenerator() : _mapping(nullptr), _view(nullptr), _frame(0) {}
	~FrameGenerator();

	HRESULT SetD3DManager(IUnknown*, UINT, UINT) { return S_OK; }
	const bool HasD3DManager() const { return false; }
	HRESULT EnsureRenderTarget(UINT, UINT) { return EnsureMapping(); }
	HRESULT Generate(IMFSample* sample, REFGUID format, IMFSample** outSample);
};
