#pragma once
// Tandem: skalowanie obrazu NV12 metodą dwuliniową (gładko, bez "schodków").
// Używane przez dekoder (obraz z iPhone'a w innym rozmiarze niż 1920x1080)
// i przez kamerę (aplikacja wybrała 1280x720, a Tandem.exe zawsze daje 1920x1080).
#include <vector>

namespace NV12Scale
{
	// Pozycje próbek dla jednej osi: indeks lewego/górnego piksela i waga (0-256) prawego/dolnego.
	struct Tap { UINT32 i0, i1, w; };

	inline void MakeTaps(std::vector<Tap>& taps, UINT32 srcLen, UINT32 dstLen)
	{
		taps.resize(dstLen);
		for (UINT32 d = 0; d < dstLen; d++)
		{
			// Środek piksela docelowego w układzie źródła (8 bitów części ułamkowej).
			INT64 pos = ((INT64)(2 * d + 1) * srcLen * 256) / (2 * (INT64)dstLen) - 128;
			if (pos < 0) pos = 0;
			UINT32 i0 = (UINT32)(pos >> 8);
			if (i0 > srcLen - 1) i0 = srcLen - 1;
			taps[d].i0 = i0;
			taps[d].i1 = i0 + 1 < srcLen ? i0 + 1 : srcLen - 1;
			taps[d].w = (UINT32)(pos & 255);
		}
	}

	// Jedna płaszczyzna: "channels" = 1 dla Y, 2 dla przeplatanych UV.
	inline void ScalePlane(const BYTE* src, LONG srcPitch, UINT32 sw, UINT32 sh,
		BYTE* dst, LONG dstPitch, UINT32 dw, UINT32 dh, UINT32 channels)
	{
		std::vector<Tap> xs, ys;
		MakeTaps(xs, sw, dw);
		MakeTaps(ys, sh, dh);
		for (UINT32 y = 0; y < dh; y++)
		{
			const BYTE* r0 = src + (size_t)ys[y].i0 * srcPitch;
			const BYTE* r1 = src + (size_t)ys[y].i1 * srcPitch;
			UINT32 wy = ys[y].w;
			BYTE* out = dst + (size_t)y * dstPitch;
			for (UINT32 x = 0; x < dw; x++)
			{
				const Tap& t = xs[x];
				for (UINT32 c = 0; c < channels; c++)
				{
					UINT32 a = r0[t.i0 * channels + c], b = r0[t.i1 * channels + c];
					UINT32 p = r1[t.i0 * channels + c], q = r1[t.i1 * channels + c];
					UINT32 top = a * (256 - t.w) + b * t.w;
					UINT32 bottom = p * (256 - t.w) + q * t.w;
					out[x * channels + c] = (BYTE)((top * (256 - wy) + bottom * wy + 32768) >> 16);
				}
			}
		}
	}

	// Cała klatka NV12: Y (sw x sh) i UV (sw/2 par x sh/2) ze wskaźnikami na obie płaszczyzny.
	inline void Scale(const BYTE* srcY, const BYTE* srcUV, LONG srcPitch, UINT32 sw, UINT32 sh,
		BYTE* dstY, BYTE* dstUV, LONG dstPitch, UINT32 dw, UINT32 dh)
	{
		ScalePlane(srcY, srcPitch, sw, sh, dstY, dstPitch, dw, dh, 1);
		ScalePlane(srcUV, srcPitch, sw / 2, sh / 2, dstUV, dstPitch, dw / 2, dh / 2, 2);
	}
}
