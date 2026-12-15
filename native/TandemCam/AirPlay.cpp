// Tandem: klonowanie ekranu iPhone'a (AirPlay) – część, której nie da się napisać w C#:
// odszyfrowanie klucza strumienia zabezpieczonego FairPlay (v3). Kod playfair/ pochodzi z projektu
// UxPlay (https://github.com/FDH2/UxPlay, licencja GPL-3, playfair/LICENSE.md) – bez zmian.
// Reszta protokołu (ogłoszenie, parowanie, RTSP, FairPlay v2, deszyfrowanie obrazu) jest w C#: AirPlay/*.cs.
#include "pch.h"

extern "C" void playfair_decrypt(unsigned char* message3, unsigned char* cipherText, unsigned char* keyOut);

// keyMessage = 164 bajty z drugiego fp-setup, encryptedKey = 72 bajty "ekey" z SETUP → 16 bajtów klucza AES.
extern "C" int __stdcall TandemAirPlay_Playfair(const unsigned char* keyMessage, const unsigned char* encryptedKey, unsigned char* keyOut)
{
	if (!keyMessage || !encryptedKey || !keyOut) return -1;
	unsigned char message[164];
	unsigned char cipher[72];
	memcpy(message, keyMessage, sizeof(message));
	memcpy(cipher, encryptedKey, sizeof(cipher));
	playfair_decrypt(message, cipher, keyOut);
	return 0;
}
