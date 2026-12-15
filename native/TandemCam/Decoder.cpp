// Tandem: dekoder H.264 (Media Foundation, wbudowany w Windows) dla obrazu z iPhone'a.
// Woła go Tandem.exe: wejście = klatka H.264 w formacie Annex-B (SPS/PPS przed klatkami kluczowymi),
// wyjście = NV12 1920x1080 (z przeskalowaniem, jeśli telefon przysłał inny rozmiar).
#include "pch.h"
#include <codecapi.h>
#include "NV12Scale.h"

#pragma comment(lib, "mfplat")
#pragma comment(lib, "mfuuid")

// CLSID_CMSH264DecoderMFT z wmcodecdsp.h – wpisany ręcznie, bo ten nagłówek gryzie się z uuids.h (DirectDraw).
static const GUID Tandem_CLSID_H264Decoder = { 0x62CE7E72, 0x4C71, 0x4D20, { 0xB1, 0x5D, 0x45, 0x28, 0x31, 0xA8, 0x7D, 0x9D } };

namespace
{
	struct TandemDecoder
	{
		wil::com_ptr_nothrow<IMFTransform> mft;
		UINT32 width = 0;        // rozmiar bufora wyjściowego (np. 1920x1088)
		UINT32 height = 0;
		UINT32 displayWidth = 0; // widoczny obszar (np. 1920x1080)
		UINT32 displayHeight = 0;
		bool outputReady = false;
	};

	HRESULT SetOutputType(TandemDecoder* d)
	{
		for (DWORD i = 0; ; i++)
		{
			wil::com_ptr_nothrow<IMFMediaType> type;
			auto hr = d->mft->GetOutputAvailableType(0, i, &type);
			if (hr == MF_E_NO_MORE_TYPES) return MF_E_INVALIDMEDIATYPE;
			RETURN_IF_FAILED(hr);

			GUID subtype{};
			if (FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) || subtype != MFVideoFormat_NV12) continue;

			RETURN_IF_FAILED(d->mft->SetOutputType(0, type.get(), 0));
			RETURN_IF_FAILED(MFGetAttributeSize(type.get(), MF_MT_FRAME_SIZE, &d->width, &d->height));

			MFVideoArea area{};
			if (SUCCEEDED(type->GetBlob(MF_MT_MINIMUM_DISPLAY_APERTURE, (UINT8*)&area, sizeof(area), nullptr))
				&& area.Area.cx > 0 && area.Area.cy > 0)
			{
				d->displayWidth = (UINT32)area.Area.cx;
				d->displayHeight = (UINT32)area.Area.cy;
			}
			else
			{
				d->displayWidth = d->width;
				d->displayHeight = d->height;
			}
			d->outputReady = true;
			return S_OK;
		}
	}

	// Kopiuje (albo skaluje dwuliniowo) klatkę NV12 do 1920x1080 z ciasnym wierszem.
	void CopyToTarget(const TandemDecoder* d, const BYTE* src, LONG pitch, BYTE* dst, UINT32 dstW, UINT32 dstH)
	{
		const BYTE* srcUV = src + (size_t)pitch * d->height;
		BYTE* dstUV = dst + (size_t)dstW * dstH;
		UINT32 sw = d->displayWidth, sh = d->displayHeight;

		if (sw == dstW && sh == dstH)
		{
			for (UINT32 y = 0; y < dstH; y++)
				memcpy(dst + (size_t)y * dstW, src + (size_t)y * pitch, dstW);
			for (UINT32 y = 0; y < dstH / 2; y++)
				memcpy(dstUV + (size_t)y * dstW, srcUV + (size_t)y * pitch, dstW);
			return;
		}

		NV12Scale::Scale(src, srcUV, pitch, sw, sh, dst, dstUV, (LONG)dstW, dstW, dstH);
	}

	HRESULT CopySample(TandemDecoder* d, IMFSample* sample, BYTE* out, int outLen)
	{
		const UINT32 dstW = 1920, dstH = 1080;
		RETURN_HR_IF(E_INVALIDARG, outLen < (int)(dstW * dstH * 3 / 2));

		wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
		RETURN_IF_FAILED(sample->ConvertToContiguousBuffer(&buffer));

		wil::com_ptr_nothrow<IMF2DBuffer> buffer2D;
		if (SUCCEEDED(buffer->QueryInterface(IID_PPV_ARGS(&buffer2D))))
		{
			BYTE* scan0 = nullptr;
			LONG pitch = 0;
			RETURN_IF_FAILED(buffer2D->Lock2D(&scan0, &pitch));
			if (pitch > 0) CopyToTarget(d, scan0, pitch, out, dstW, dstH);
			buffer2D->Unlock2D();
			return S_OK;
		}

		BYTE* data = nullptr;
		DWORD max = 0, len = 0;
		RETURN_IF_FAILED(buffer->Lock(&data, &max, &len));
		if (len >= d->width * d->height * 3 / 2)
			CopyToTarget(d, data, (LONG)d->width, out, dstW, dstH);
		buffer->Unlock();
		return S_OK;
	}

	// Odbiera wszystkie gotowe klatki; do "out" trafia najnowsza.
	HRESULT DrainOutput(TandemDecoder* d, BYTE* out, int outLen, int* got)
	{
		for (int guard = 0; guard < 16; guard++)
		{
			MFT_OUTPUT_STREAM_INFO info{};
			RETURN_IF_FAILED(d->mft->GetOutputStreamInfo(0, &info));

			wil::com_ptr_nothrow<IMFSample> own;
			MFT_OUTPUT_DATA_BUFFER output{};
			if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)))
			{
				wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
				RETURN_IF_FAILED(MFCreateMemoryBuffer(info.cbSize ? info.cbSize : 1920 * 1088 * 3 / 2, &buffer));
				RETURN_IF_FAILED(MFCreateSample(&own));
				RETURN_IF_FAILED(own->AddBuffer(buffer.get()));
				output.pSample = own.get();
			}

			DWORD status = 0;
			auto hr = d->mft->ProcessOutput(0, 1, &output, &status);
			if (output.pEvents) output.pEvents->Release();

			if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
			if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
			{
				RETURN_IF_FAILED(SetOutputType(d));
				continue;
			}
			if (FAILED(hr))
			{
				if (!own && output.pSample) output.pSample->Release();
				return hr;
			}

			if (output.pSample)
			{
				if (d->outputReady && SUCCEEDED(CopySample(d, output.pSample, out, outLen)))
					*got = 1;
				if (!own) output.pSample->Release(); // próbkę dał dekoder
			}
		}
		return S_OK;
	}
}

namespace
{
	inline BYTE Clamp255(int v) { return (BYTE)(v < 0 ? 0 : v > 255 ? 255 : v); }

	// NV12 (BT.709, zakres ograniczony – tak koduje iPhone) → BGRA w natywnym rozmiarze, do okna „Ekran iPhone'a”.
	void Nv12ToBgra(const TandemDecoder* d, const BYTE* src, LONG pitch, BYTE* dst)
	{
		const UINT32 w = d->displayWidth, h = d->displayHeight;
		const BYTE* uvPlane = src + (size_t)pitch * d->height;
		for (UINT32 y = 0; y < h; y++)
		{
			const BYTE* yRow = src + (size_t)y * pitch;
			const BYTE* uvRow = uvPlane + (size_t)(y / 2) * pitch;
			BYTE* out = dst + (size_t)y * w * 4;
			for (UINT32 x = 0; x < w; x++)
			{
				int c = 298 * ((int)yRow[x] - 16);
				int u = (int)uvRow[x & ~1u] - 128;
				int v = (int)uvRow[(x & ~1u) + 1] - 128;
				out[0] = Clamp255((c + 541 * u + 128) >> 8);
				out[1] = Clamp255((c - 55 * u - 136 * v + 128) >> 8);
				out[2] = Clamp255((c + 459 * v + 128) >> 8);
				out[3] = 255;
				out += 4;
			}
		}
	}

	HRESULT CopySampleBgra(TandemDecoder* d, IMFSample* sample, BYTE* out, int outLen, int* width, int* height, int* got)
	{
		*width = (int)d->displayWidth;
		*height = (int)d->displayHeight;
		if (outLen < (int)(d->displayWidth * d->displayHeight * 4)) return S_FALSE; // za mały bufor – Tandem powiększy

		wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
		RETURN_IF_FAILED(sample->ConvertToContiguousBuffer(&buffer));
		wil::com_ptr_nothrow<IMF2DBuffer> buffer2D;
		if (SUCCEEDED(buffer->QueryInterface(IID_PPV_ARGS(&buffer2D))))
		{
			BYTE* scan0 = nullptr;
			LONG pitch = 0;
			RETURN_IF_FAILED(buffer2D->Lock2D(&scan0, &pitch));
			if (pitch > 0) { Nv12ToBgra(d, scan0, pitch, out); *got = 1; }
			buffer2D->Unlock2D();
			return S_OK;
		}
		BYTE* data = nullptr;
		DWORD max = 0, len = 0;
		RETURN_IF_FAILED(buffer->Lock(&data, &max, &len));
		if (len >= d->width * d->height * 3 / 2) { Nv12ToBgra(d, data, (LONG)d->width, out); *got = 1; }
		buffer->Unlock();
		return S_OK;
	}

	HRESULT DrainOutputBgra(TandemDecoder* d, BYTE* out, int outLen, int* width, int* height, int* got)
	{
		for (int guard = 0; guard < 16; guard++)
		{
			MFT_OUTPUT_STREAM_INFO info{};
			RETURN_IF_FAILED(d->mft->GetOutputStreamInfo(0, &info));

			wil::com_ptr_nothrow<IMFSample> own;
			MFT_OUTPUT_DATA_BUFFER output{};
			if (!(info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)))
			{
				wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
				RETURN_IF_FAILED(MFCreateMemoryBuffer(info.cbSize ? info.cbSize : 4096 * 2304 * 3 / 2, &buffer));
				RETURN_IF_FAILED(MFCreateSample(&own));
				RETURN_IF_FAILED(own->AddBuffer(buffer.get()));
				output.pSample = own.get();
			}

			DWORD status = 0;
			auto hr = d->mft->ProcessOutput(0, 1, &output, &status);
			if (output.pEvents) output.pEvents->Release();

			if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return S_OK;
			if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
			{
				RETURN_IF_FAILED(SetOutputType(d));
				continue;
			}
			if (FAILED(hr))
			{
				if (!own && output.pSample) output.pSample->Release();
				return hr;
			}
			if (output.pSample)
			{
				if (d->outputReady) CopySampleBgra(d, output.pSample, out, outLen, width, height, got);
				if (!own) output.pSample->Release();
			}
		}
		return S_OK;
	}
}

extern "C" void* __stdcall TandemCam_DecoderOpen(int width, int height)
{
	auto hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	(void)hrCo; // RPC_E_CHANGED_MODE też jest OK
	if (FAILED(MFStartup(MF_VERSION))) return nullptr;

	auto d = new (std::nothrow) TandemDecoder();
	if (!d) return nullptr;

	auto fail = [d]() -> void* { delete d; return nullptr; };
	if (FAILED(CoCreateInstance(Tandem_CLSID_H264Decoder, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&d->mft)))) return fail();

	// Małe opóźnienie: dekoder oddaje klatkę od razu, bez kolejki.
	wil::com_ptr_nothrow<IMFAttributes> attrs;
	if (SUCCEEDED(d->mft->GetAttributes(&attrs)))
		attrs->SetUINT32(CODECAPI_AVLowLatencyMode, TRUE);

	wil::com_ptr_nothrow<IMFMediaType> input;
	if (FAILED(MFCreateMediaType(&input))) return fail();
	input->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
	input->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264);
	MFSetAttributeSize(input.get(), MF_MT_FRAME_SIZE, width > 0 ? width : 1920, height > 0 ? height : 1080);
	MFSetAttributeRatio(input.get(), MF_MT_FRAME_RATE, 30, 1);
	input->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
	if (FAILED(d->mft->SetInputType(0, input.get(), 0))) return fail();

	SetOutputType(d); // może się nie udać przed pierwszą klatką – wtedy STREAM_CHANGE ustawi go później

	d->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
	d->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
	return d;
}

extern "C" HRESULT __stdcall TandemCam_DecoderDecode(void* handle, const BYTE* data, int length, LONG64 time100ns,
	BYTE* out, int outLength, int* got)
{
	RETURN_HR_IF_NULL(E_POINTER, handle);
	RETURN_HR_IF_NULL(E_POINTER, data);
	RETURN_HR_IF_NULL(E_POINTER, got);
	*got = 0;
	auto d = (TandemDecoder*)handle;

	wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
	RETURN_IF_FAILED(MFCreateMemoryBuffer((DWORD)length, &buffer));
	BYTE* dst = nullptr;
	RETURN_IF_FAILED(buffer->Lock(&dst, nullptr, nullptr));
	memcpy(dst, data, length);
	buffer->Unlock();
	RETURN_IF_FAILED(buffer->SetCurrentLength((DWORD)length));

	wil::com_ptr_nothrow<IMFSample> sample;
	RETURN_IF_FAILED(MFCreateSample(&sample));
	RETURN_IF_FAILED(sample->AddBuffer(buffer.get()));
	sample->SetSampleTime(time100ns);
	sample->SetSampleDuration(333333);

	auto hr = d->mft->ProcessInput(0, sample.get(), 0);
	if (hr == MF_E_NOTACCEPTING)
	{
		RETURN_IF_FAILED(DrainOutput(d, out, outLength, got));
		hr = d->mft->ProcessInput(0, sample.get(), 0);
	}
	RETURN_IF_FAILED(hr);
	return DrainOutput(d, out, outLength, got);
}

extern "C" void __stdcall TandemCam_DecoderClose(void* handle)
{
	auto d = (TandemDecoder*)handle;
	if (!d) return;
	if (d->mft)
	{
		d->mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
		d->mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
	}
	delete d;
	MFShutdown();
}

// Klonowanie ekranu: jak TandemCam_DecoderDecode, ale wyjście w natywnym rozmiarze jako BGRA (32 bity).
// Za mały bufor: *width/*height podają potrzebny rozmiar, *got = 0 (Tandem powiększy bufor, następna klatka się zmieści).
extern "C" HRESULT __stdcall TandemCam_DecoderDecodeBgra(void* handle, const BYTE* data, int length, LONG64 time100ns,
	BYTE* out, int outLength, int* width, int* height, int* got)
{
	RETURN_HR_IF_NULL(E_POINTER, handle);
	RETURN_HR_IF_NULL(E_POINTER, data);
	RETURN_HR_IF_NULL(E_POINTER, got);
	RETURN_HR_IF_NULL(E_POINTER, width);
	RETURN_HR_IF_NULL(E_POINTER, height);
	*got = 0;
	auto d = (TandemDecoder*)handle;

	wil::com_ptr_nothrow<IMFMediaBuffer> buffer;
	RETURN_IF_FAILED(MFCreateMemoryBuffer((DWORD)length, &buffer));
	BYTE* dst = nullptr;
	RETURN_IF_FAILED(buffer->Lock(&dst, nullptr, nullptr));
	memcpy(dst, data, length);
	buffer->Unlock();
	RETURN_IF_FAILED(buffer->SetCurrentLength((DWORD)length));

	wil::com_ptr_nothrow<IMFSample> sample;
	RETURN_IF_FAILED(MFCreateSample(&sample));
	RETURN_IF_FAILED(sample->AddBuffer(buffer.get()));
	sample->SetSampleTime(time100ns);
	sample->SetSampleDuration(166666);

	auto hr = d->mft->ProcessInput(0, sample.get(), 0);
	if (hr == MF_E_NOTACCEPTING)
	{
		RETURN_IF_FAILED(DrainOutputBgra(d, out, outLength, width, height, got));
		hr = d->mft->ProcessInput(0, sample.get(), 0);
	}
	RETURN_IF_FAILED(hr);
	return DrainOutputBgra(d, out, outLength, width, height, got);
}
