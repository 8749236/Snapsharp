// Hand-written ICorDebug COM interop, transcribed from dotnet/runtime src/coreclr/inc/cordebug.idl (v8.0.0).
// Every interface lists ALL of its methods in vtable order; methods snap never calls use IntPtr for
// parameter types it doesn't need, but the slot count and order must match the IDL exactly.
// Uses the .NET 8 COM source generator, so it works on Linux (CoreCLR) as well as Windows.

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Snap.CorDebug;

static class HR
{
    public const int S_OK = 0, S_FALSE = 1;
    public static bool Ok(int hr) => hr >= 0;
}

static class CorElementType
{
    public const int End = 0x0, Void = 0x1, Boolean = 0x2, Char = 0x3, I1 = 0x4, U1 = 0x5, I2 = 0x6, U2 = 0x7,
        I4 = 0x8, U4 = 0x9, I8 = 0xa, U8 = 0xb, R4 = 0xc, R8 = 0xd, String = 0xe, Ptr = 0xf, ByRef = 0x10,
        ValueType = 0x11, Class = 0x12, Var = 0x13, Array = 0x14, GenericInst = 0x15, TypedByRef = 0x16,
        I = 0x18, U = 0x19, FnPtr = 0x1b, Object = 0x1c, SzArray = 0x1d, MVar = 0x1e;
}

[GeneratedComInterface, Guid("3d6f5f61-7538-11d3-8d5b-00104b35e7ef")]
partial interface ICorDebug
{
    [PreserveSig] int Initialize();
    [PreserveSig] int Terminate();
    [PreserveSig] int SetManagedHandler(ICorDebugManagedCallback pCallback);
    [PreserveSig] int SetUnmanagedHandler(IntPtr pCallback);
    [PreserveSig] int CreateProcess(IntPtr lpApplicationName, IntPtr lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        int bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment, IntPtr lpCurrentDirectory,
        IntPtr lpStartupInfo, IntPtr lpProcessInformation, int debuggingFlags, out ICorDebugProcess ppProcess);
    [PreserveSig] int DebugActiveProcess(uint id, int win32Attach, out ICorDebugProcess ppProcess);
    [PreserveSig] int EnumerateProcesses(out IntPtr ppProcess);
    [PreserveSig] int GetProcess(uint dwProcessId, out ICorDebugProcess ppProcess);
    [PreserveSig] int CanLaunchOrAttach(uint dwProcessId, int win32DebuggingEnabled);
}

[GeneratedComInterface, Guid("3d6f5f62-7538-11d3-8d5b-00104b35e7ef")]
partial interface ICorDebugController
{
    [PreserveSig] int Stop(uint dwTimeoutIgnored);
    [PreserveSig] int Continue(int fIsOutOfBand);
    [PreserveSig] int IsRunning(out int pbRunning);
    [PreserveSig] int HasQueuedCallbacks(IntPtr pThread, out int pbQueued);
    [PreserveSig] int EnumerateThreads(out ICorDebugThreadEnum ppThreads);
    [PreserveSig] int SetAllThreadsDebugState(int state, IntPtr pExceptThisThread);
    [PreserveSig] int Detach();
    [PreserveSig] int Terminate(uint exitCode);
    [PreserveSig] int CanCommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
    [PreserveSig] int CommitChanges(uint cSnapshots, IntPtr pSnapshots, out IntPtr pError);
}

[GeneratedComInterface, Guid("3d6f5f64-7538-11d3-8d5b-00104b35e7ef")]
partial interface ICorDebugProcess : ICorDebugController
{
    [PreserveSig] int GetID(out uint pdwProcessId);
    [PreserveSig] int GetHandle(out IntPtr phProcessHandle);
    [PreserveSig] int GetThread(uint dwThreadId, out ICorDebugThread ppThread);
    [PreserveSig] int EnumerateObjects(out IntPtr ppObjects);
    [PreserveSig] int IsTransitionStub(ulong address, out int pbTransitionStub);
    [PreserveSig] int IsOSSuspended(uint threadID, out int pbSuspended);
    [PreserveSig] int GetThreadContext(uint threadID, uint contextSize, IntPtr context);
    [PreserveSig] int SetThreadContext(uint threadID, uint contextSize, IntPtr context);
    [PreserveSig] int ReadMemory(ulong address, uint size, IntPtr buffer, out nuint read);
    [PreserveSig] int WriteMemory(ulong address, uint size, IntPtr buffer, out nuint written);
    [PreserveSig] int ClearCurrentException(uint threadID);
    [PreserveSig] int EnableLogMessages(int fOnOff);
    [PreserveSig] int ModifyLogSwitch(IntPtr pLogSwitchName, int lLevel);
    [PreserveSig] int EnumerateAppDomains(out IntPtr ppAppDomains);
    [PreserveSig] int GetObject(out ICorDebugValue ppObject);
    [PreserveSig] int ThreadForFiberCookie(uint fiberCookie, out IntPtr ppThread);
    [PreserveSig] int GetHelperThreadID(out uint pThreadID);
}

[GeneratedComInterface, Guid("3d6f5f63-7538-11d3-8d5b-00104b35e7ef")]
partial interface ICorDebugAppDomain : ICorDebugController
{
    [PreserveSig] int GetProcess(out ICorDebugProcess ppProcess);
    [PreserveSig] int EnumerateAssemblies(out IntPtr ppAssemblies);
    [PreserveSig] int GetModuleFromMetaDataInterface(IntPtr pIMetaData, out IntPtr ppModule);
    [PreserveSig] int EnumerateBreakpoints(out IntPtr ppBreakpoints);
    [PreserveSig] int EnumerateSteppers(out IntPtr ppSteppers);
    [PreserveSig] int IsAttached(out int pbAttached);
    [PreserveSig] int GetName(uint cchName, out uint pcchName, IntPtr szName);
    [PreserveSig] int GetObject(out ICorDebugValue ppObject);
    [PreserveSig] int Attach();
    [PreserveSig] int GetID(out uint pId);
}

[GeneratedComInterface, Guid("938c6d66-7fb6-4f69-b389-425b8987329b")]
partial interface ICorDebugThread
{
    [PreserveSig] int GetProcess(out ICorDebugProcess ppProcess);
    [PreserveSig] int GetID(out uint pdwThreadId);
    [PreserveSig] int GetHandle(out IntPtr phThreadHandle);
    [PreserveSig] int GetAppDomain(out ICorDebugAppDomain ppAppDomain);
    [PreserveSig] int SetDebugState(int state);
    [PreserveSig] int GetDebugState(out int pState);
    [PreserveSig] int GetUserState(out int pState);
    [PreserveSig] int GetCurrentException(out ICorDebugValue ppExceptionObject);
    [PreserveSig] int ClearCurrentException();
    [PreserveSig] int CreateStepper(out ICorDebugStepper ppStepper);
    [PreserveSig] int EnumerateChains(out ICorDebugChainEnum ppChains);
    [PreserveSig] int GetActiveChain(out ICorDebugChain ppChain);
    [PreserveSig] int GetActiveFrame(out ICorDebugFrame ppFrame);
    [PreserveSig] int GetRegisterSet(out IntPtr ppRegisters);
    [PreserveSig] int CreateEval(out IntPtr ppEval);
    [PreserveSig] int GetObject(out ICorDebugValue ppObject);
}

[GeneratedComInterface, Guid("CC7BCAEE-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugChain
{
    [PreserveSig] int GetThread(out ICorDebugThread ppThread);
    [PreserveSig] int GetStackRange(out ulong pStart, out ulong pEnd);
    [PreserveSig] int GetContext(out IntPtr ppContext);
    [PreserveSig] int GetCaller(out ICorDebugChain ppChain);
    [PreserveSig] int GetCallee(out ICorDebugChain ppChain);
    [PreserveSig] int GetPrevious(out ICorDebugChain ppChain);
    [PreserveSig] int GetNext(out ICorDebugChain ppChain);
    [PreserveSig] int IsManaged(out int pManaged);
    [PreserveSig] int EnumerateFrames(out ICorDebugFrameEnum ppFrames);
    [PreserveSig] int GetActiveFrame(out ICorDebugFrame ppFrame);
    [PreserveSig] int GetRegisterSet(out IntPtr ppRegisters);
    [PreserveSig] int GetReason(out int pReason);
}

[GeneratedComInterface, Guid("CC7BCAEF-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugFrame
{
    [PreserveSig] int GetChain(out ICorDebugChain ppChain);
    [PreserveSig] int GetCode(out ICorDebugCode ppCode);
    [PreserveSig] int GetFunction(out ICorDebugFunction ppFunction);
    [PreserveSig] int GetFunctionToken(out uint pToken);
    [PreserveSig] int GetStackRange(out ulong pStart, out ulong pEnd);
    [PreserveSig] int GetCaller(out ICorDebugFrame ppFrame);
    [PreserveSig] int GetCallee(out ICorDebugFrame ppFrame);
    [PreserveSig] int CreateStepper(out ICorDebugStepper ppStepper);
}

[GeneratedComInterface, Guid("03E26311-4F76-11d3-88C6-006097945418")]
partial interface ICorDebugILFrame : ICorDebugFrame
{
    [PreserveSig] int GetIP(out uint pnOffset, out int pMappingResult);
    [PreserveSig] int SetIP(uint nOffset);
    [PreserveSig] int EnumerateLocalVariables(out ICorDebugValueEnum ppValueEnum);
    [PreserveSig] int GetLocalVariable(uint dwIndex, out ICorDebugValue ppValue);
    [PreserveSig] int EnumerateArguments(out ICorDebugValueEnum ppValueEnum);
    [PreserveSig] int GetArgument(uint dwIndex, out ICorDebugValue ppValue);
    [PreserveSig] int GetStackDepth(out uint pDepth);
    [PreserveSig] int GetStackValue(uint dwIndex, out ICorDebugValue ppValue);
    [PreserveSig] int CanSetIP(uint nOffset);
}

[GeneratedComInterface, Guid("CC7BCAF3-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugFunction
{
    [PreserveSig] int GetModule(out ICorDebugModule ppModule);
    [PreserveSig] int GetClass(out ICorDebugClass ppClass);
    [PreserveSig] int GetToken(out uint pMethodDef);
    [PreserveSig] int GetILCode(out ICorDebugCode ppCode);
    [PreserveSig] int GetNativeCode(out ICorDebugCode ppCode);
    [PreserveSig] int CreateBreakpoint(out ICorDebugFunctionBreakpoint ppBreakpoint);
    [PreserveSig] int GetLocalVarSigToken(out uint pmdSig);
    [PreserveSig] int GetCurrentVersionNumber(out uint pnCurrentVersion);
}

[GeneratedComInterface, Guid("dba2d8c1-e5c5-4069-8c13-10a7c6abf43d")]
partial interface ICorDebugModule
{
    [PreserveSig] int GetProcess(out ICorDebugProcess ppProcess);
    [PreserveSig] int GetBaseAddress(out ulong pAddress);
    [PreserveSig] int GetAssembly(out IntPtr ppAssembly);
    [PreserveSig] int GetName(uint cchName, out uint pcchName, IntPtr szName);
    [PreserveSig] int EnableJITDebugging(int bTrackJITInfo, int bAllowJitOpts);
    [PreserveSig] int EnableClassLoadCallbacks(int bClassLoadCallbacks);
    [PreserveSig] int GetFunctionFromToken(uint methodDef, out ICorDebugFunction ppFunction);
    [PreserveSig] int GetFunctionFromRVA(ulong rva, out ICorDebugFunction ppFunction);
    [PreserveSig] int GetClassFromToken(uint typeDef, out ICorDebugClass ppClass);
    [PreserveSig] int CreateBreakpoint(out IntPtr ppBreakpoint);
    [PreserveSig] int GetEditAndContinueSnapshot(out IntPtr ppEditAndContinueSnapshot);
    [PreserveSig] int GetMetaDataInterface(IntPtr riid, out IntPtr ppObj);
    [PreserveSig] int GetToken(out uint pToken);
    [PreserveSig] int IsDynamic(out int pDynamic);
    [PreserveSig] int GetGlobalVariableValue(uint fieldDef, out ICorDebugValue ppValue);
    [PreserveSig] int GetSize(out uint pcBytes);
    [PreserveSig] int IsInMemory(out int pInMemory);
}

[GeneratedComInterface, Guid("CC7BCAF4-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugCode
{
    [PreserveSig] int IsIL(out int pbIL);
    [PreserveSig] int GetFunction(out ICorDebugFunction ppFunction);
    [PreserveSig] int GetAddress(out ulong pStart);
    [PreserveSig] int GetSize(out uint pcBytes);
    [PreserveSig] int CreateBreakpoint(uint offset, out ICorDebugFunctionBreakpoint ppBreakpoint);
    [PreserveSig] int GetCode(uint startOffset, uint endOffset, uint cBufferAlloc, IntPtr buffer, out uint pcBufferSize);
    [PreserveSig] int GetVersionNumber(out uint nVersion);
    [PreserveSig] int GetILToNativeMapping(uint cMap, out uint pcMap, IntPtr map);
    [PreserveSig] int GetEnCRemapSequencePoints(uint cMap, out uint pcMap, IntPtr offsets);
}

[GeneratedComInterface, Guid("CC7BCAE8-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugBreakpoint
{
    [PreserveSig] int Activate(int bActive);
    [PreserveSig] int IsActive(out int pbActive);
}

[GeneratedComInterface, Guid("CC7BCAE9-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugFunctionBreakpoint : ICorDebugBreakpoint
{
    [PreserveSig] int GetFunction(out ICorDebugFunction ppFunction);
    [PreserveSig] int GetOffset(out uint pnOffset);
}

[GeneratedComInterface, Guid("CC7BCAF7-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugValue
{
    [PreserveSig] int GetType(out int pType);
    [PreserveSig] int GetSize(out uint pSize);
    [PreserveSig] int GetAddress(out ulong pAddress);
    [PreserveSig] int CreateBreakpoint(out IntPtr ppBreakpoint);
}

[GeneratedComInterface, Guid("5E0B54E7-D88A-4626-9420-A691E0A78B49")]
partial interface ICorDebugValue2
{
    [PreserveSig] int GetExactType(out ICorDebugType ppType);
}

[GeneratedComInterface, Guid("CC7BCAF8-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugGenericValue : ICorDebugValue
{
    [PreserveSig] int GetValue(IntPtr pTo);
    [PreserveSig] int SetValue(IntPtr pFrom);
}

[GeneratedComInterface, Guid("CC7BCAF9-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugReferenceValue : ICorDebugValue
{
    [PreserveSig] int IsNull(out int pbNull);
    [PreserveSig] int GetValue(out ulong pValue);
    [PreserveSig] int SetValue(ulong value);
    [PreserveSig] int Dereference(out ICorDebugValue ppValue);
    [PreserveSig] int DereferenceStrong(out ICorDebugValue ppValue);
}

[GeneratedComInterface, Guid("CC7BCAFA-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugHeapValue : ICorDebugValue
{
    [PreserveSig] int IsValid(out int pbValid);
    [PreserveSig] int CreateRelocBreakpoint(out IntPtr ppBreakpoint);
}

[GeneratedComInterface, Guid("18AD3D6E-B7D2-11d2-BD04-0000F80849BD")]
partial interface ICorDebugObjectValue : ICorDebugValue
{
    [PreserveSig] int GetClass(out ICorDebugClass ppClass);
    [PreserveSig] int GetFieldValue(ICorDebugClass pClass, uint fieldDef, out ICorDebugValue ppValue);
    [PreserveSig] int GetVirtualMethod(uint memberRef, out ICorDebugFunction ppFunction);
    [PreserveSig] int GetContext(out IntPtr ppContext);
    [PreserveSig] int IsValueClass(out int pbIsValueClass);
    [PreserveSig] int GetManagedCopy(out IntPtr ppObject);
    [PreserveSig] int SetFromManagedCopy(IntPtr pObject);
}

[GeneratedComInterface, Guid("CC7BCAFC-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugBoxValue : ICorDebugHeapValue
{
    [PreserveSig] int GetObject(out ICorDebugObjectValue ppObject);
}

[GeneratedComInterface, Guid("CC7BCAFD-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugStringValue : ICorDebugHeapValue
{
    [PreserveSig] int GetLength(out uint pcchString);
    [PreserveSig] int GetString(uint cchString, out uint pcchString, IntPtr szString);
}

[GeneratedComInterface, Guid("0405B0DF-A660-11d2-BD02-0000F80849BD")]
partial interface ICorDebugArrayValue : ICorDebugHeapValue
{
    [PreserveSig] int GetElementType(out int pType);
    [PreserveSig] int GetRank(out uint pnRank);
    [PreserveSig] int GetCount(out uint pnCount);
    [PreserveSig] int GetDimensions(uint cdim, IntPtr dims);
    [PreserveSig] int HasBaseIndicies(out int pbHasBaseIndicies);
    [PreserveSig] int GetBaseIndicies(uint cdim, IntPtr indices);
    [PreserveSig] int GetElement(uint cdim, IntPtr indices, out ICorDebugValue ppValue);
    [PreserveSig] int GetElementAtPosition(uint nPosition, out ICorDebugValue ppValue);
}

[GeneratedComInterface, Guid("CC7BCAEC-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugStepper
{
    [PreserveSig] int IsActive(out int pbActive);
    [PreserveSig] int Deactivate();
    [PreserveSig] int SetInterceptMask(int mask);
    [PreserveSig] int SetUnmappedStopMask(int mask);
    [PreserveSig] int Step(int bStepIn);
    [PreserveSig] int StepRange(int bStepIn, IntPtr ranges, uint cRangeCount);
    [PreserveSig] int StepOut();
    [PreserveSig] int SetRangeIL(int bIL);
}

[GeneratedComInterface, Guid("E3AC4D6C-9CB7-43e6-96CC-B21540E5083C")]
partial interface ICorDebugHeapValue2
{
    [PreserveSig] int CreateHandle(int type, out ICorDebugHandleValue ppHandle);
}

[GeneratedComInterface, Guid("029596E8-276B-46a1-9821-732E96BBB00B")]
partial interface ICorDebugHandleValue : ICorDebugReferenceValue
{
    [PreserveSig] int GetHandleType(out int pType);
    [PreserveSig] int Dispose();
}

[GeneratedComInterface, Guid("D613F0BB-ACE1-4c19-BD72-E4C08D5DA7F5")]
partial interface ICorDebugType
{
    [PreserveSig] int GetType(out int ty);
    [PreserveSig] int GetClass(out ICorDebugClass ppClass);
    [PreserveSig] int EnumerateTypeParameters(out ICorDebugTypeEnum ppTyParEnum);
    [PreserveSig] int GetFirstTypeParameter(out ICorDebugType value);
    [PreserveSig] int GetBase(out ICorDebugType pBase);
    [PreserveSig] int GetStaticFieldValue(uint fieldDef, IntPtr pFrame, out ICorDebugValue ppValue);
    [PreserveSig] int GetRank(out uint pnRank);
}

[GeneratedComInterface, Guid("CC7BCAF5-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugClass
{
    [PreserveSig] int GetModule(out ICorDebugModule pModule);
    [PreserveSig] int GetToken(out uint pTypeDef);
    [PreserveSig] int GetStaticFieldValue(uint fieldDef, IntPtr pFrame, out ICorDebugValue ppValue);
}

[GeneratedComInterface, Guid("CC7BCB01-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugEnum
{
    [PreserveSig] int Skip(uint celt);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IntPtr ppEnum);
    [PreserveSig] int GetCount(out uint pcelt);
}

[GeneratedComInterface, Guid("CC7BCB0A-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugValueEnum : ICorDebugEnum
{
    [PreserveSig] int Next(uint celt, out ICorDebugValue values, out uint pceltFetched);
}

[GeneratedComInterface, Guid("CC7BCB06-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugThreadEnum : ICorDebugEnum
{
    [PreserveSig] int Next(uint celt, out ICorDebugThread threads, out uint pceltFetched);
}

[GeneratedComInterface, Guid("CC7BCB08-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugChainEnum : ICorDebugEnum
{
    [PreserveSig] int Next(uint celt, out ICorDebugChain chains, out uint pceltFetched);
}

[GeneratedComInterface, Guid("CC7BCB07-8A68-11d2-983C-0000F808342D")]
partial interface ICorDebugFrameEnum : ICorDebugEnum
{
    [PreserveSig] int Next(uint celt, out ICorDebugFrame frames, out uint pceltFetched);
}

[GeneratedComInterface, Guid("10F27499-9DF2-43ce-8333-A321D7C99CB4")]
partial interface ICorDebugTypeEnum : ICorDebugEnum
{
    [PreserveSig] int Next(uint celt, out ICorDebugType values, out uint pceltFetched);
}

[GeneratedComInterface, Guid("3d6f5f60-7538-11d3-8d5b-00104b35e7ef")]
partial interface ICorDebugManagedCallback
{
    [PreserveSig] int Breakpoint(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint);
    [PreserveSig] int StepComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugStepper pStepper, int reason);
    [PreserveSig] int Break(ICorDebugAppDomain pAppDomain, ICorDebugThread thread);
    [PreserveSig] int Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int unhandled);
    [PreserveSig] int EvalComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval);
    [PreserveSig] int EvalException(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval);
    [PreserveSig] int CreateProcess(ICorDebugProcess pProcess);
    [PreserveSig] int ExitProcess(ICorDebugProcess pProcess);
    [PreserveSig] int CreateThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread);
    [PreserveSig] int ExitThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread);
    [PreserveSig] int LoadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule);
    [PreserveSig] int UnloadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule);
    [PreserveSig] int LoadClass(ICorDebugAppDomain pAppDomain, ICorDebugClass c);
    [PreserveSig] int UnloadClass(ICorDebugAppDomain pAppDomain, ICorDebugClass c);
    [PreserveSig] int DebuggerError(ICorDebugProcess pProcess, int errorHR, uint errorCode);
    [PreserveSig] int LogMessage(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, IntPtr pLogSwitchName, IntPtr pMessage);
    [PreserveSig] int LogSwitch(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, uint ulReason, IntPtr pLogSwitchName, IntPtr pParentName);
    [PreserveSig] int CreateAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain);
    [PreserveSig] int ExitAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain);
    [PreserveSig] int LoadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly);
    [PreserveSig] int UnloadAssembly(ICorDebugAppDomain pAppDomain, IntPtr pAssembly);
    [PreserveSig] int ControlCTrap(ICorDebugProcess pProcess);
    [PreserveSig] int NameChange(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread);
    [PreserveSig] int UpdateModuleSymbols(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule, IntPtr pSymbolStream);
    [PreserveSig] int EditAndContinueRemap(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pFunction, int fAccurate);
    [PreserveSig] int BreakpointSetError(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint, uint dwError);
}

[GeneratedComInterface, Guid("250E5EEA-DB5C-4C76-B6F3-8C46F12E3203")]
partial interface ICorDebugManagedCallback2
{
    [PreserveSig] int FunctionRemapOpportunity(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pOldFunction, ICorDebugFunction pNewFunction, uint oldILOffset);
    [PreserveSig] int CreateConnection(ICorDebugProcess pProcess, uint dwConnectionId, IntPtr pConnName);
    [PreserveSig] int ChangeConnection(ICorDebugProcess pProcess, uint dwConnectionId);
    [PreserveSig] int DestroyConnection(ICorDebugProcess pProcess, uint dwConnectionId);
    [PreserveSig] int Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFrame pFrame, uint nOffset, int dwEventType, uint dwFlags);
    [PreserveSig] int ExceptionUnwind(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int dwEventType, uint dwFlags);
    [PreserveSig] int FunctionRemapComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pFunction);
    [PreserveSig] int MDANotification(ICorDebugController pController, ICorDebugThread pThread, IntPtr pMDA);
}

// ---------------------------------------------------------------------------------------------
// .NET Framework hosting interfaces (metahost.h), used only on Windows to get ICorDebug for desktop CLR v4.
// ---------------------------------------------------------------------------------------------

[GeneratedComInterface, Guid("D332DB9E-B9B3-4125-8207-A14884F53216")]
partial interface ICLRMetaHost
{
    [PreserveSig] int GetRuntime(IntPtr pwzVersion, in Guid riid, out IntPtr ppRuntime);
    [PreserveSig] int GetVersionFromFile(IntPtr pwzFilePath, IntPtr pwzBuffer, ref uint pcchBuffer);
    [PreserveSig] int EnumerateInstalledRuntimes(out IntPtr ppEnumerator);
    [PreserveSig] int EnumerateLoadedRuntimes(IntPtr hndProcess, out IntPtr ppEnumerator);
    [PreserveSig] int RequestRuntimeLoadedNotification(IntPtr pCallbackFunction);
    [PreserveSig] int QueryLegacyV2RuntimeBinding(in Guid riid, out IntPtr ppUnk);
    [PreserveSig] int ExitProcess(int iExitCode);
}

[GeneratedComInterface, Guid("BD39D1D2-BA2F-486a-89B0-B4B0CB466891")]
partial interface ICLRRuntimeInfo
{
    [PreserveSig] int GetVersionString(IntPtr pwzBuffer, ref uint pcchBuffer);
    [PreserveSig] int GetRuntimeDirectory(IntPtr pwzBuffer, ref uint pcchBuffer);
    [PreserveSig] int IsLoaded(IntPtr hndProcess, out int pbLoaded);
    [PreserveSig] int LoadErrorString(uint iResourceID, IntPtr pwzBuffer, ref uint pcchBuffer, int iLocaleID);
    [PreserveSig] int LoadLibrary(IntPtr pwzDllName, out IntPtr phndModule);
    [PreserveSig] int GetProcAddress(IntPtr pszProcName, out IntPtr ppProc);
    [PreserveSig] int GetInterface(in Guid rclsid, in Guid riid, out IntPtr ppUnk);
    [PreserveSig] int IsLoadable(out int pbLoadable);
    [PreserveSig] int SetDefaultStartupFlags(uint dwStartupFlags, IntPtr pwzHostConfigFile);
    [PreserveSig] int GetDefaultStartupFlags(out uint pdwStartupFlags, IntPtr pwzHostConfigFile, ref uint pcchHostConfigFile);
    [PreserveSig] int BindAsLegacyV2Runtime();
    [PreserveSig] int IsStarted(out int pbStarted, out uint pdwStartupFlags);
}
