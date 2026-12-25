using System.Runtime.InteropServices;

namespace Tandem.PcScreen;

/// <summary>
/// Obiekt COM wołany wprost przez tablicę metod. Direct3D i Media Foundation nie mają gotowych klas w .NET,
/// a potrzebujemy z nich kilkunastu metod – nie warto dla nich dokładać obcej biblioteki.
/// Numery metod pochodzą z nagłówków Windows SDK (dxgi1_2.h, d3d11.h, mftransform.h…).
/// </summary>
internal unsafe sealed class Com : IDisposable
{
    public void* P { get; private set; }

    public Com(void* pointer) => P = pointer;

    public void* Slot(int index) => (*(void***)P)[index];

    public Com? TryQuery(Guid iid)
    {
        void* result = null;
        int hr = ((delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)Slot(0))(P, &iid, &result);
        return hr >= 0 && result != null ? new Com(result) : null;
    }

    public Com Query(Guid iid) => TryQuery(iid) ?? throw new COMException("Brak interfejsu " + iid, unchecked((int)0x80004002));

    public void Dispose()
    {
        if (P == null) return;
        var p = P;
        P = null;
        ((delegate* unmanaged[Stdcall]<void*, uint>)(*(void***)p)[2])(p);
        GC.SuppressFinalize(this);
    }

    // Obiekty zwalniamy sami; finalizator tylko ratuje przed wyciekiem, gdy konstruktor obok rzucił wyjątek.
    ~Com() => Dispose();

    public static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} (0x{hr:X8})", hr);
    }
}
