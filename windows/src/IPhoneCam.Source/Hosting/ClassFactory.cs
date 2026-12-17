// Forked from VCamNetSampleSourceAOT/Hosting/ClassFactory.cs by Simon Mourier (MIT, see LICENSE-VCamNetSample.txt).
// Change: one factory per camera slot; it creates that slot's activator.
namespace IPhoneCam.Source.Hosting;

[GeneratedComClass]
public partial class ClassFactory(int slot) : IClassFactory
{
    HRESULT IClassFactory.CreateInstance(nint pUnkOuter, in Guid riid, out nint ppvObject)
    {
        ComHosting.Trace($"slot:{slot} riid:{riid}");
        ppvObject = 0;
        if (pUnkOuter != 0)
            return Constants.CLASS_E_NOAGGREGATION;

        try
        {
            ppvObject = ComObject.GetOrCreateComInstance(new Activator(slot), riid);
            return ppvObject == 0 ? Constants.E_NOINTERFACE : Constants.S_OK;
        }
        catch (Exception e)
        {
            ppvObject = 0;
            return ComHosting.Fail(e);
        }
    }

    HRESULT IClassFactory.LockServer(BOOL fLock) => Constants.S_OK;
}
