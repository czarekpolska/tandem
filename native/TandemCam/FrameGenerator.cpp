#include "pch.h"
#include "Undocumented.h"
#include "Tools.h"
#include "EnumNames.h"
#include "MFTools.h"
#include "FrameGenerator.h"
#include <sddl.h>
#include "NV12Scale.h"

FrameGenerator::~FrameGenerator()
{
	if (_view) UnmapViewOfFile(_view);
	if (_mapping) CloseHandle(_mapping);
}

// Pamięć tworzy ta DLL (działa w usłudze Frame Server, która może tworzyć obiekty Global\),
// z uprawnieniami dla zalogowanych użytkowników, żeby Tandem.exe mógł do niej pisać.
HRESULT FrameGenerator::EnsureMapping()
{
	if (_view) return S_OK;

	PSECURITY_DESCRIPTOR sd = nullptr;
	// SYSTEM, LocalService, administratorzy i zalogowani interaktywnie użytkownicy: pełny dostęp.
	if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;SY)(A;;GA;;;LS)(A;;GA;;;BA)(A;;GA;;;IU)(A;;GA;;;AU)",
		SDDL_REVISION_1, &sd, nullptr))
		RETURN_LAST_ERROR();

	SECURITY_ATTRIBUTES sa{ sizeof(sa), sd, FALSE };
	auto mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, TANDEM_MAPPING_SIZE, TANDEM_MAPPING_NAME);
	LocalFree(sd);
	if (!mapping)
	{
		// Nie w usłudze (np. Tandem.exe ładuje DLL tylko po to, by uruchomić kamerę) – spróbuj otworzyć istniejącą.
		mapping = OpenFileMappingW(FILE_MAP_ALL_ACCESS, FALSE, TANDEM_MAPPING_NAME);
		if (!mapping) RETURN_LAST_ERROR();
	}

	auto view = (BYTE*)MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, TANDEM_MAPPING_SIZE);
	if (!view)
	{
		auto err = GetLastError();
		CloseHandle(mapping);
		RETURN_WIN32(err);
	}

	auto header = (TandemFrameHeader*)view;
	if (header->magic != TANDEM_MAGIC)
	{
		header->width = TANDEM_WIDTH;
		header->height = TANDEM_HEIGHT;
		header->version = 2;
		header->magic = TANDEM_MAGIC;
	}

	_mapping = mapping;
	_view = view;
	header->consumerWidth = (LONG)_outWidth;
	header->consumerHeight = (LONG)_outHeight;
	header->consumerFps = (LONG)_outFps;
	WINTRACE(L"Tandem: shared memory ready");
	return S_OK;
}

void FrameGenerator::SetOutputFormat(UINT32 width, UINT32 height, UINT32 fps)
{
	if (width >= 16 && height >= 16 && width <= TANDEM_WIDTH && height <= TANDEM_HEIGHT)
	{
		_outWidth = width & ~1u;
		_outHeight = height & ~1u;
	}
	if (fps > 0) _outFps = fps;
	if (_view)
	{
		auto header = (TandemFrameHeader*)_view;
		InterlockedExchange(&header->consumerWidth, (LONG)_outWidth);
		InterlockedExchange(&header->consumerHeight, (LONG)_outHeight);
		InterlockedExchange(&header->consumerFps, (LONG)_outFps);
	}
}

// Ciemnoszary obraz (Y=24, UV=128), gdy Tandem.exe nic nie wysyła.
static void FillFallback(BYTE* dst, LONG pitch, UINT32 width, UINT32 height)
{
	for (UINT y = 0; y < height; y++)
		memset(dst + (size_t)y * pitch, 24, width);
	auto uv = dst + (size_t)height * pitch;
	for (UINT y = 0; y < height / 2; y++)
		memset(uv + (size_t)y * pitch, 128, width);
}

// Pamięć współdzielona ma zawsze 1920x1080; dla mniejszego formatu (np. 720p) – skalowanie.
static void CopyNV12(const BYTE* src, BYTE* dst, LONG pitch, UINT32 width, UINT32 height)
{
	if (width != TANDEM_WIDTH || height != TANDEM_HEIGHT)
	{
		NV12Scale::Scale(src, src + (size_t)TANDEM_WIDTH * TANDEM_HEIGHT, TANDEM_WIDTH, TANDEM_WIDTH, TANDEM_HEIGHT,
			dst, dst + (size_t)height * pitch, pitch, width, height);
		return;
	}
	if (pitch == TANDEM_WIDTH)
	{
		memcpy(dst, src, TANDEM_FRAME_SIZE);
		return;
	}
	// Y i UV mają tę samą szerokość wiersza; razem 1.5 * wysokość wierszy.
	for (UINT y = 0; y < TANDEM_HEIGHT * 3 / 2; y++)
		memcpy(dst + (size_t)y * pitch, src + (size_t)y * TANDEM_WIDTH, TANDEM_WIDTH);
}

HRESULT FrameGenerator::Generate(IMFSample* sample, REFGUID format, IMFSample** outSample)
{
	RETURN_HR_IF_NULL(E_POINTER, sample);
	RETURN_HR_IF_NULL(E_POINTER, outSample);
	*outSample = nullptr;
	RETURN_HR_IF(E_NOTIMPL, format != MFVideoFormat_NV12);

	LOG_IF_FAILED(EnsureMapping());

	wil::com_ptr_nothrow<IMFMediaBuffer> mediaBuffer;
	RETURN_IF_FAILED(sample->GetBufferByIndex(0, &mediaBuffer));
	wil::com_ptr_nothrow<IMF2DBuffer2> buffer2D;
	BYTE* scanline;
	LONG pitch;
	BYTE* start;
	DWORD length;
	RETURN_IF_FAILED(mediaBuffer->QueryInterface(IID_PPV_ARGS(&buffer2D)));
	RETURN_IF_FAILED(buffer2D->Lock2DSize(MF2DBuffer_LockFlags_Write, &scanline, &pitch, &start, &length));

	bool copied = false;
	if (_view && pitch > 0)
	{
		auto header = (TandemFrameHeader*)_view;
		auto now = (LONG64)GetTickCount64();
		InterlockedExchange64(&header->consumerTick, now);

		auto produced = header->producerTick;
		if (produced && now - produced < TANDEM_STALE_MS)
		{
			auto slot = header->readySlot & 1;
			CopyNV12(_view + TANDEM_HEADER_SIZE + (size_t)slot * TANDEM_FRAME_SIZE, scanline, pitch, _outWidth, _outHeight);
			copied = true;
		}
	}
	if (!copied && pitch > 0)
		FillFallback(scanline, pitch, _outWidth, _outHeight);

	buffer2D->Unlock2D();
	_frame++;
	sample->AddRef();
	*outSample = sample;
	return S_OK;
}
