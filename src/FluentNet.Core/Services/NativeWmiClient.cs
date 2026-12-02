#if NET8_0_OR_GREATER
using System.Globalization;
using System.Runtime.InteropServices;

namespace FluentNet.Core.Services;

/// <summary>
/// Pure NativeAOT-compatible Win32 COM WMI client using direct vtable calls against IWbemLocator /
/// IWbemServices / IEnumWbemClassObject / IWbemClassObject. Avoids reflection, built-in COM RCW
/// wrappers, and Microsoft.Management.Infrastructure's dynamic delegate stubs.
/// </summary>
internal static unsafe class NativeWmiClient
{
    private static readonly Guid ClsidWbemLocator = new("4590f811-1d3a-11d0-891f-00aa004b2e24");
    private static readonly Guid IidWbemLocator = new("dc12a687-737f-11cf-884d-00aa004b2e24");

    private const uint ClsctxInprocServer = 1;
    private const uint CoinitMultithreaded = 0;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const uint RpcCAuthnWinnt = 10;
    private const uint RpcCAuthzNone = 0;
    private const uint RpcCAuthnLevelCall = 3;
    private const uint RpcCImpLevelImpersonate = 3;

    private const int WbemFlagUpdateOnly = 0x1;
    private const int WbemFlagReturnImmediately = 0x10;
    private const int WbemFlagForwardOnly = 0x20;
    private const int WbemFlagNonsystemOnly = 0x40;
    private const int WbemInfinite = -1;
    private const int WbemSNoMoreData = 0x40005;
    private const int WbemENotFound = unchecked((int)0x80041002);

    private const ushort VtEmpty = 0;
    private const ushort VtNull = 1;
    private const ushort VtI2 = 2;
    private const ushort VtI4 = 3;
    private const ushort VtR4 = 4;
    private const ushort VtR8 = 5;
    private const ushort VtBstr = 8;
    private const ushort VtBool = 11;
    private const ushort VtVariant = 12;
    private const ushort VtI1 = 16;
    private const ushort VtUi1 = 17;
    private const ushort VtUi2 = 18;
    private const ushort VtUi4 = 19;
    private const ushort VtI8 = 20;
    private const ushort VtUi8 = 21;
    private const ushort VtArray = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Variant24
    {
        public ushort vt;
        public ushort r1;
        public ushort r2;
        public ushort r3;
        public nint ptr1;
        public nint ptr2;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [DllImport("ole32.dll")]
    private static extern int CoSetProxyBlanket(
        nint pProxy,
        uint dwAuthnSvc,
        uint dwAuthzSvc,
        nint pServerPrincName,
        uint dwAuthnLevel,
        uint dwImpLevel,
        nint pAuthInfo,
        uint dwCapabilities);

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SysAllocString(string? psz);

    [DllImport("oleaut32.dll")]
    private static extern void SysFreeString(nint bstr);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(Variant24* pvarg);

    [DllImport("oleaut32.dll")]
    private static extern nint SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayPutElement(nint psa, int* rgIndices, void* pv);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetElement(nint psa, int* rgIndices, void* pv);

    public static IEnumerable<Dictionary<string, string>> Query(
        string namespacePath,
        string wqlQuery,
        CancellationToken cancellationToken = default)
    {
        var results = new List<Dictionary<string, string>>();
        WithServices(namespacePath, pServices =>
        {
            nint pEnum = ExecQuery(pServices, wqlQuery);
            try
            {
                nint* enumVtbl = *(nint**)pEnum;
                var nextObj = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, out uint, int>)enumVtbl[4];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nint pObj = nint.Zero;
                    int hr = nextObj(pEnum, WbemInfinite, 1, &pObj, out uint returned);
                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    if (returned == 0 || pObj == nint.Zero)
                    {
                        break;
                    }

                    try
                    {
                        results.Add(ReadAllProperties(pObj));
                    }
                    finally
                    {
                        Release(pObj);
                    }
                }
            }
            finally
            {
                Release(pEnum);
            }
        });
        return results;
    }

    public static (bool Succeeded, string Message) ModifyProperty(
        string namespacePath,
        string wqlQuery,
        string propertyName,
        object newValue)
    {
        try
        {
            (bool Succeeded, string Message) result = (false, $"WMI instance not found for query: {wqlQuery}");
            WithServices(namespacePath, pServices =>
            {
                nint pObj = QueryFirstObject(pServices, wqlQuery);
                if (pObj == nint.Zero)
                {
                    return;
                }

                try
                {
                    nint* objVtbl = *(nint**)pObj;
                    var getProp = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant24*, int*, int*, int>)objVtbl[4];
                    var putProp = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant24*, int, int>)objVtbl[5];

                    Variant24 curVal = default;
                    int cimType = 0;
                    int flavor = 0;
                    int hr;
                    fixed (char* pPropName = propertyName)
                    {
                        hr = getProp(pObj, pPropName, 0, &curVal, &cimType, &flavor);
                    }

                    if (hr == WbemENotFound)
                    {
                        result = (false, $"Property '{propertyName}' not found on WMI instance.");
                        return;
                    }

                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    ushort curVt = curVal.vt;
                    _ = VariantClear(&curVal);

                    Variant24 writeVal = BuildVariantForCimType(newValue, cimType, curVt);
                    try
                    {
                        fixed (char* pPropName = propertyName)
                        {
                            hr = putProp(pObj, pPropName, 0, &writeVal, 0);
                        }

                        if (hr < 0)
                        {
                            Marshal.ThrowExceptionForHR(hr);
                        }
                    }
                    finally
                    {
                        _ = VariantClear(&writeVal);
                    }

                    nint* svcVtbl = *(nint**)pServices;
                    var putInstance = (delegate* unmanaged[Stdcall]<nint, nint, int, nint, nint, int>)svcVtbl[14];
                    hr = putInstance(pServices, pObj, WbemFlagUpdateOnly, nint.Zero, nint.Zero);
                    if (hr < 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    result = (true, "OK");
                }
                finally
                {
                    Release(pObj);
                }
            });
            return result;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static bool TryInvokeMethod(
        string namespacePath,
        string wqlQuery,
        string methodName,
        IReadOnlyDictionary<string, string[]>? stringArrayArgs,
        out string errorMessage)
    {
        string? err = null;
        bool ok = false;
        try
        {
            WithServices(namespacePath, pServices =>
            {
                nint pObj = QueryFirstObject(pServices, wqlQuery);
                if (pObj == nint.Zero)
                {
                    err = $"WMI instance not found for query: {wqlQuery}";
                    return;
                }

                nint pClass = nint.Zero;
                nint pInSig = nint.Zero;
                nint pInParams = nint.Zero;
                nint pOutParams = nint.Zero;
                nint bstrPath = nint.Zero;
                nint bstrClass = nint.Zero;
                nint bstrMethod = nint.Zero;
                try
                {
                    string objPath = ReadStringProperty(pObj, "__PATH");
                    string className = ReadStringProperty(pObj, "__CLASS");
                    if (string.IsNullOrWhiteSpace(objPath) || string.IsNullOrWhiteSpace(className))
                    {
                        err = "WMI instance missing __PATH or __CLASS.";
                        return;
                    }

                    nint* svcVtbl = *(nint**)pServices;
                    if (stringArrayArgs is { Count: > 0 })
                    {
                        bstrClass = SysAllocString(className);
                        var getObject = (delegate* unmanaged[Stdcall]<nint, nint, int, nint, out nint, nint, int>)svcVtbl[6];
                        int hrObj = getObject(pServices, bstrClass, 0, nint.Zero, out pClass, nint.Zero);
                        if (hrObj < 0) Marshal.ThrowExceptionForHR(hrObj);

                        nint* clsVtbl = *(nint**)pClass;
                        var getMethod = (delegate* unmanaged[Stdcall]<nint, char*, int, out nint, nint, int>)clsVtbl[19];
                        int hrMeth;
                        fixed (char* pMeth = methodName)
                        {
                            hrMeth = getMethod(pClass, pMeth, 0, out pInSig, nint.Zero);
                        }

                        if (hrMeth < 0) Marshal.ThrowExceptionForHR(hrMeth);
                        if (pInSig != nint.Zero)
                        {
                            nint* inSigVtbl = *(nint**)pInSig;
                            var spawnInstance = (delegate* unmanaged[Stdcall]<nint, int, out nint, int>)inSigVtbl[15];
                            int hrSpawn = spawnInstance(pInSig, 0, out pInParams);
                            if (hrSpawn < 0) Marshal.ThrowExceptionForHR(hrSpawn);

                            nint* inParamsVtbl = *(nint**)pInParams;
                            var putArg = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant24*, int, int>)inParamsVtbl[5];
                            foreach (KeyValuePair<string, string[]> kv in stringArrayArgs)
                            {
                                Variant24 arrVar = BuildBstrSafeArrayVariant(kv.Value);
                                try
                                {
                                    int hrPut;
                                    fixed (char* pArgName = kv.Key)
                                    {
                                        hrPut = putArg(pInParams, pArgName, 0, &arrVar, 0);
                                    }

                                    if (hrPut < 0) Marshal.ThrowExceptionForHR(hrPut);
                                }
                                finally
                                {
                                    _ = VariantClear(&arrVar);
                                }
                            }
                        }
                    }

                    bstrPath = SysAllocString(objPath);
                    bstrMethod = SysAllocString(methodName);
                    var execMethod = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint, out nint, nint, int>)svcVtbl[24];
                    int hrExec = execMethod(pServices, bstrPath, bstrMethod, 0, nint.Zero, pInParams, out pOutParams, nint.Zero);
                    if (hrExec < 0)
                    {
                        Marshal.ThrowExceptionForHR(hrExec);
                    }

                    if (pOutParams != nint.Zero)
                    {
                        nint* outVtbl = *(nint**)pOutParams;
                        var getRet = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant24*, int*, int*, int>)outVtbl[4];
                        Variant24 retVal = default;
                        int retCim = 0;
                        int retFlavor = 0;
                        int hrRet;
                        fixed (char* pRetName = "ReturnValue")
                        {
                            hrRet = getRet(pOutParams, pRetName, 0, &retVal, &retCim, &retFlavor);
                        }

                        if (hrRet >= 0)
                        {
                            try
                            {
                                string rv = FormatVariant(&retVal, retCim);
                                if (uint.TryParse(rv, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint code) && code != 0)
                                {
                                    err = $"WMI method {methodName} returned code {code}.";
                                    return;
                                }
                            }
                            finally
                            {
                                _ = VariantClear(&retVal);
                            }
                        }
                    }

                    ok = true;
                }
                finally
                {
                    if (bstrMethod != nint.Zero) SysFreeString(bstrMethod);
                    if (bstrPath != nint.Zero) SysFreeString(bstrPath);
                    if (bstrClass != nint.Zero) SysFreeString(bstrClass);
                    Release(pOutParams);
                    Release(pInParams);
                    Release(pInSig);
                    Release(pClass);
                    Release(pObj);
                }
            });
        }
        catch (Exception ex)
        {
            err = ex.Message;
            ok = false;
        }

        errorMessage = err ?? string.Empty;
        return ok;
    }

    private static void WithServices(string namespacePath, Action<nint> action)
    {
        int hrInit = CoInitializeEx(nint.Zero, CoinitMultithreaded);
        bool mustUninit = hrInit == 0 || hrInit == 1;
        if (hrInit < 0 && hrInit != RpcEChangedMode)
        {
            Marshal.ThrowExceptionForHR(hrInit);
        }

        nint pLocator = nint.Zero;
        nint pServices = nint.Zero;
        nint bstrNs = nint.Zero;
        try
        {
            int hr = CoCreateInstance(in ClsidWbemLocator, nint.Zero, ClsctxInprocServer, in IidWbemLocator, out pLocator);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            bstrNs = SysAllocString(namespacePath);
            nint* locVtbl = *(nint**)pLocator;
            var connectServer = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int, nint, nint, out nint, int>)locVtbl[3];
            hr = connectServer(pLocator, bstrNs, nint.Zero, nint.Zero, nint.Zero, 0, nint.Zero, nint.Zero, out pServices);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            _ = CoSetProxyBlanket(pServices, RpcCAuthnWinnt, RpcCAuthzNone, nint.Zero, RpcCAuthnLevelCall, RpcCImpLevelImpersonate, nint.Zero, 0);
            action(pServices);
        }
        finally
        {
            if (bstrNs != nint.Zero) SysFreeString(bstrNs);
            Release(pServices);
            Release(pLocator);
            if (mustUninit)
            {
                CoUninitialize();
            }
        }
    }

    private static nint ExecQuery(nint pServices, string wqlQuery)
    {
        nint bstrWql = SysAllocString("WQL");
        nint bstrQuery = SysAllocString(wqlQuery);
        try
        {
            nint* svcVtbl = *(nint**)pServices;
            var execQuery = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, out nint, int>)svcVtbl[20];
            int hr = execQuery(pServices, bstrWql, bstrQuery, WbemFlagForwardOnly | WbemFlagReturnImmediately, nint.Zero, out nint pEnum);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            _ = CoSetProxyBlanket(pEnum, RpcCAuthnWinnt, RpcCAuthzNone, nint.Zero, RpcCAuthnLevelCall, RpcCImpLevelImpersonate, nint.Zero, 0);
            return pEnum;
        }
        finally
        {
            if (bstrQuery != nint.Zero) SysFreeString(bstrQuery);
            if (bstrWql != nint.Zero) SysFreeString(bstrWql);
        }
    }

    private static nint QueryFirstObject(nint pServices, string wqlQuery)
    {
        nint pEnum = ExecQuery(pServices, wqlQuery);
        try
        {
            nint* enumVtbl = *(nint**)pEnum;
            var nextObj = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, out uint, int>)enumVtbl[4];
            nint pObj = nint.Zero;
            int hr = nextObj(pEnum, WbemInfinite, 1, &pObj, out uint returned);
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }

            return returned > 0 ? pObj : nint.Zero;
        }
        finally
        {
            Release(pEnum);
        }
    }

    private static Dictionary<string, string> ReadAllProperties(nint pObj)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        nint* objVtbl = *(nint**)pObj;
        var beginEnum = (delegate* unmanaged[Stdcall]<nint, int, int>)objVtbl[8];
        var nextProp = (delegate* unmanaged[Stdcall]<nint, int, nint*, Variant24*, int*, int*, int>)objVtbl[9];
        var endEnum = (delegate* unmanaged[Stdcall]<nint, int>)objVtbl[10];

        int hr = beginEnum(pObj, WbemFlagNonsystemOnly);
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        try
        {
            while (true)
            {
                nint bstrName = nint.Zero;
                Variant24 val = default;
                int cimType = 0;
                int flavor = 0;
                hr = nextProp(pObj, 0, &bstrName, &val, &cimType, &flavor);
                if (hr == WbemSNoMoreData)
                {
                    break;
                }

                if (hr < 0)
                {
                    Marshal.ThrowExceptionForHR(hr);
                }

                try
                {
                    string propName = bstrName != nint.Zero ? Marshal.PtrToStringBSTR(bstrName) : string.Empty;
                    if (!string.IsNullOrEmpty(propName))
                    {
                        dict[propName] = FormatVariant(&val, cimType);
                    }
                }
                finally
                {
                    if (bstrName != nint.Zero) SysFreeString(bstrName);
                    _ = VariantClear(&val);
                }
            }
        }
        finally
        {
            _ = endEnum(pObj);
        }

        return dict;
    }

    private static string ReadStringProperty(nint pObj, string propertyName)
    {
        nint* objVtbl = *(nint**)pObj;
        var getProp = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant24*, int*, int*, int>)objVtbl[4];
        Variant24 val = default;
        int cimType = 0;
        int flavor = 0;
        int hr;
        fixed (char* pName = propertyName)
        {
            hr = getProp(pObj, pName, 0, &val, &cimType, &flavor);
        }

        if (hr < 0)
        {
            return string.Empty;
        }

        try
        {
            return FormatVariant(&val, cimType);
        }
        finally
        {
            _ = VariantClear(&val);
        }
    }

    private static Variant24 BuildVariantForCimType(object newValue, int cimType, ushort currentVt)
    {
        var v = new Variant24();
        switch (cimType)
        {
            case 11: // CIM_BOOLEAN
                v.vt = VtBool;
                *(short*)&v.ptr1 = Convert.ToBoolean(newValue, CultureInfo.InvariantCulture) ? (short)-1 : (short)0;
                return v;
            case 8: // CIM_STRING
            case 20: // CIM_SINT64 (WMI Automation maps 64-bit ints to BSTR)
            case 21: // CIM_UINT64
                v.vt = VtBstr;
                v.ptr1 = SysAllocString(Convert.ToString(newValue, CultureInfo.InvariantCulture) ?? string.Empty);
                return v;
            case 17: // CIM_UINT8
                v.vt = VtUi1;
                *(byte*)&v.ptr1 = Convert.ToByte(newValue, CultureInfo.InvariantCulture);
                return v;
            case 16: // CIM_SINT8
                v.vt = VtI1;
                *(sbyte*)&v.ptr1 = Convert.ToSByte(newValue, CultureInfo.InvariantCulture);
                return v;
            case 2: // CIM_SINT16
            case 18: // CIM_UINT16
            case 3: // CIM_SINT32
                v.vt = VtI4;
                *(int*)&v.ptr1 = Convert.ToInt32(newValue, CultureInfo.InvariantCulture);
                return v;
            case 19: // CIM_UINT32
                uint u32 = Convert.ToUInt32(newValue, CultureInfo.InvariantCulture);
                if (currentVt == VtUi4 || u32 > int.MaxValue)
                {
                    v.vt = VtUi4;
                    *(uint*)&v.ptr1 = u32;
                }
                else
                {
                    v.vt = VtI4;
                    *(int*)&v.ptr1 = (int)u32;
                }
                return v;
            default:
                if (newValue is bool b)
                {
                    v.vt = VtBool;
                    *(short*)&v.ptr1 = b ? (short)-1 : (short)0;
                }
                else if (newValue is int i)
                {
                    v.vt = VtI4;
                    *(int*)&v.ptr1 = i;
                }
                else if (newValue is uint u)
                {
                    v.vt = VtI4;
                    *(int*)&v.ptr1 = unchecked((int)u);
                }
                else
                {
                    v.vt = VtBstr;
                    v.ptr1 = SysAllocString(Convert.ToString(newValue, CultureInfo.InvariantCulture) ?? string.Empty);
                }
                return v;
        }
    }

    private static Variant24 BuildBstrSafeArrayVariant(string[] values)
    {
        nint psa = SafeArrayCreateVector(VtBstr, 0, (uint)values.Length);
        if (psa == nint.Zero)
        {
            throw new OutOfMemoryException("Failed to allocate SAFEARRAY for WMI method argument.");
        }

        for (int i = 0; i < values.Length; i++)
        {
            int idx = i;
            nint bstr = SysAllocString(values[i]);
            int hr;
            try
            {
                hr = SafeArrayPutElement(psa, &idx, (void*)bstr);
            }
            finally
            {
                if (bstr != nint.Zero) SysFreeString(bstr);
            }

            if (hr < 0)
            {
                var cleanup = new Variant24 { vt = VtArray | VtBstr, ptr1 = psa };
                _ = VariantClear(&cleanup);
                Marshal.ThrowExceptionForHR(hr);
            }
        }

        return new Variant24 { vt = VtArray | VtBstr, ptr1 = psa };
    }

    private static string FormatVariant(Variant24* v, int cimType)
    {
        ushort vt = v->vt;
        if (vt == VtEmpty || vt == VtNull)
        {
            return string.Empty;
        }

        if ((vt & VtArray) != 0)
        {
            nint psa = v->ptr1;
            if (psa == nint.Zero ||
                SafeArrayGetLBound(psa, 1, out int lb) < 0 ||
                SafeArrayGetUBound(psa, 1, out int ub) < 0 ||
                ub < lb)
            {
                return string.Empty;
            }

            ushort elemVt = (ushort)(vt & 0x0FFF);
            var list = new List<string>(ub - lb + 1);
            for (int i = lb; i <= ub; i++)
            {
                int idx = i;
                if (elemVt == VtBstr)
                {
                    nint b = nint.Zero;
                    if (SafeArrayGetElement(psa, &idx, &b) >= 0)
                    {
                        try { list.Add(b != nint.Zero ? Marshal.PtrToStringBSTR(b) : string.Empty); }
                        finally { if (b != nint.Zero) SysFreeString(b); }
                    }
                }
                else if (elemVt == VtVariant)
                {
                    Variant24 elem = default;
                    if (SafeArrayGetElement(psa, &idx, &elem) >= 0)
                    {
                        try { list.Add(FormatVariant(&elem, cimType)); }
                        finally { _ = VariantClear(&elem); }
                    }
                }
                else if (elemVt == VtUi4 || elemVt == VtI4)
                {
                    int val = 0;
                    if (SafeArrayGetElement(psa, &idx, &val) >= 0)
                    {
                        list.Add(elemVt == VtUi4
                            ? ((uint)val).ToString(CultureInfo.InvariantCulture)
                            : val.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (elemVt == VtUi2 || elemVt == VtI2)
                {
                    short val = 0;
                    if (SafeArrayGetElement(psa, &idx, &val) >= 0)
                    {
                        list.Add(elemVt == VtUi2
                            ? ((ushort)val).ToString(CultureInfo.InvariantCulture)
                            : val.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (elemVt == VtUi1 || elemVt == VtI1)
                {
                    byte bval = 0;
                    if (SafeArrayGetElement(psa, &idx, &bval) >= 0)
                    {
                        list.Add(elemVt == VtUi1
                            ? bval.ToString(CultureInfo.InvariantCulture)
                            : unchecked((sbyte)bval).ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (elemVt == VtBool)
                {
                    short boolVal = 0;
                    if (SafeArrayGetElement(psa, &idx, &boolVal) >= 0)
                    {
                        list.Add(boolVal != 0 ? "True" : "False");
                    }
                }
            }

            return string.Join("|", list);
        }

        return vt switch
        {
            VtBstr => v->ptr1 != nint.Zero ? Marshal.PtrToStringBSTR(v->ptr1) : string.Empty,
            VtBool => *(short*)&v->ptr1 != 0 ? "True" : "False",
            VtI2 => (*(short*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtI4 => cimType == 19
                ? (*(uint*)&v->ptr1).ToString(CultureInfo.InvariantCulture)
                : (*(int*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtI1 => (*(sbyte*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtUi1 => (*(byte*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtUi2 => (*(ushort*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtUi4 => (*(uint*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtI8 => (*(long*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtUi8 => (*(ulong*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtR4 => (*(float*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            VtR8 => (*(double*)&v->ptr1).ToString(CultureInfo.InvariantCulture),
            _ => string.Empty
        };
    }

    private static void Release(nint punk)
    {
        if (punk == nint.Zero)
        {
            return;
        }

        nint* vtbl = *(nint**)punk;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        _ = release(punk);
    }
}
#endif
