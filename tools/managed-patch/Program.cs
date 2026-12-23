// Patches the game's managed assemblies so they run on macOS arm64.
// Usage: managed-patch <Managed-dir> <linux-Facepunch.Steamworks.Posix.dll>
//
//  1. Manager.EarlyInit: neutralise Harmony PatchAll(MissingBurstFunctionFallback_*). The bundled HarmonyX 2.10.2 /
//     MonoMod 22.3 predate Apple Silicon support and throw, which aborts platform initialisation.
//  2. NetworkingManager.NetImplInit: do not create the PlayFab Party backend (crossplay). Its native libraries are
//     Windows-only and throw DllNotFoundException, which fails the whole networking init. The game already handles a
//     null secondary backend (same as the "Crossplay: Steam Only" option).
//  3. RGBManager.Init: skip the Windows-only Corsair CgSDK.
//  5. SteamPlatform.isLoggedOn: replace cached reads by the live SteamClient.IsLoggedOn (enables Join with Game ID).
//  6. SteamPlatform cloud guard: no cloud writes during CloudSyncDown or after a failed cloud read (see the comment at the patch).
//  7. PugRP.dll render trace (diagnostic): logs every DrawDeferredLight call with its caller stack when MACPORT_TRACE_RP is set.
//  8. CameraRender.Render: per-frame call into MacPortRpProbe (lighting texture statistics, enabled by MACPORT_PROBE).
// 12. Application.persistentDataPath: saves go to Application Support/Pugstorm/Core Keeper.
//  4. Steamworks: the Windows build references Facepunch.Steamworks.Win64 (64-bit Windows struct packing). Replace it
//     with the Posix assembly (macOS/Linux packing), renamed to the identity the game expects.
using Mono.Cecil;
using Mono.Cecil.Cil;

if (args.Length < 2) { Console.Error.WriteLine("usage: managed-patch <Managed-dir> <Facepunch.Steamworks.Posix.dll>"); return 2; }
string managed = args[0], posix = args[1];

// ---- 1. Harmony patch in Manager.EarlyInit
string otherPath = Path.Combine(managed, "Pug.Other.dll");
var resolver = new DefaultAssemblyResolver(); resolver.AddSearchDirectory(managed);
bool patched = false, patchedNet = false, patchedRgb = false;
int patchedLogin = 0;
bool patchedCloud = false;
using (var asm = AssemblyDefinition.ReadAssembly(otherPath, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false }))
{
    var type = asm.MainModule.GetTypes().First(t => t.Name == "Manager");
    var method = type.Methods.First(m => m.Name == "EarlyInit");
    var il = method.Body.GetILProcessor();
    foreach (var ins in method.Body.Instructions.ToList())
    {
        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) && ins.Operand is MethodReference mr
            && mr.DeclaringType.FullName == "HarmonyLib.Harmony" && mr.Name == "PatchAll"
            && mr.Parameters.Count == 1 && mr.Parameters[0].ParameterType.FullName == "System.Type")
        {
            // stack: [Harmony instance, Type] -> drop both
            var second = il.Create(OpCodes.Pop);
            ins.OpCode = OpCodes.Pop; ins.Operand = null;
            il.InsertAfter(ins, second);
            patched = true;
        }
    }
    // ---- 2. no PlayFab Party backend
    var net = asm.MainModule.GetTypes().First(t => t.Name == "NetworkingManager");
    var netInit = net.Methods.First(m => m.Name == "NetImplInit");
    foreach (var ins in netInit.Body.Instructions.ToList())
    {
        if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference ctor && ctor.DeclaringType.Name == "PlayFabPartyNetworking")
        {
            ins.OpCode = OpCodes.Ldnull; ins.Operand = null;
            patchedNet = true;
        }
    }
    // ---- 3. RGB keyboard lighting (Corsair CgSDK, Windows-only DLL): report "not initialised"
    var rgb = asm.MainModule.GetTypes().First(t => t.Name == "RGBManager");
    var rgbInit = rgb.Methods.First(m => m.Name == "Init");
    var rgbIl = rgbInit.Body.GetILProcessor();
    foreach (var ins in rgbInit.Body.Instructions.ToList())
    {
        if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr && mr.DeclaringType.Name == "CgSDK" && mr.Name == "Initialize")
        {
            for (int i = 0; i < mr.Parameters.Count; i++) rgbIl.InsertBefore(ins, rgbIl.Create(OpCodes.Pop));
            ins.OpCode = OpCodes.Ldc_I4_0; ins.Operand = null;
            patchedRgb = true;
        }
    }
    // ---- 5. SteamPlatform.IsLoggedOn is cached once at Init, before the Steam backend connection exists, so the
    //         "Join with Game ID" option (and HasNetwork) can stay hidden for the whole session. Read it live instead.
    var steamPlatform = asm.MainModule.GetTypes().First(t => t.Name == "SteamPlatform");
    MethodReference? liveLogin = null;
    foreach (var m in steamPlatform.Methods.Where(m => m.HasBody))
        foreach (var ins in m.Body.Instructions)
            if (ins.Operand is MethodReference r && r.DeclaringType.Name == "SteamClient" && r.Name == "get_IsLoggedOn") liveLogin = r;
    if (liveLogin == null) Console.WriteLine("warning: SteamClient.get_IsLoggedOn reference not found in SteamPlatform");
    else
        foreach (var m in steamPlatform.Methods.Where(m => m.HasBody))
        {
            var mil = m.Body.GetILProcessor();
            foreach (var ins in m.Body.Instructions.ToList())
                if (ins.OpCode == OpCodes.Ldfld && ins.Operand is FieldReference f && f.Name == "isLoggedOn"
                    && f.DeclaringType.Name == "SteamPlatform")
                {
                    // stack: [this] -> [live bool]
                    var call = mil.Create(OpCodes.Call, liveLogin);
                    ins.OpCode = OpCodes.Pop; ins.Operand = null;
                    mil.InsertAfter(ins, call);
                    patchedLogin++;
                }
        }
    // ---- 6. Steam only downloads cloud files when it launches the app itself. A session started by this port gets
    //         the file list but not (most of) the files: FileRead returns null. The game then uploads its fresh local
    //         default Admins.json/PlayerBans.json ("newer local file"), which conflicts with the real ones and makes
    //         Steam abort every sync (so nothing is ever downloaded or uploaded). Guard: no cloud writes or deletes
    //         while CloudSyncDown runs, and none for the rest of the session once any cloud read has failed.
    if (steamPlatform.Methods.Any(m => m.Name == "CloudRead") && asm.MainModule.GetType("MacPort.CloudGuard") == null)
    {
        var mod = asm.MainModule;
        var log = steamPlatform.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>()
            .First(r => r.DeclaringType.FullName == "UnityEngine.Debug" && r.Name == "Log" && r.Parameters.Count == 1);
        var guard = new TypeDefinition("MacPort", "CloudGuard",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, mod.TypeSystem.Object);
        var readFailed = new FieldDefinition("ReadFailed", FieldAttributes.Public | FieldAttributes.Static, mod.TypeSystem.Boolean);
        var inDown = new FieldDefinition("InDown", FieldAttributes.Public | FieldAttributes.Static, mod.TypeSystem.Boolean);
        guard.Fields.Add(readFailed); guard.Fields.Add(inDown);
        var bytes = new ArrayType(mod.TypeSystem.Byte);
        // static byte[] AfterRead(byte[] r) { if (r == null && !ReadFailed) { ReadFailed = true; Debug.Log(msg); } return r; }
        var afterRead = new MethodDefinition("AfterRead", MethodAttributes.Public | MethodAttributes.Static, bytes);
        afterRead.Parameters.Add(new ParameterDefinition(bytes));
        var a = afterRead.Body.GetILProcessor();
        var done = a.Create(OpCodes.Ldarg_0);
        a.Emit(OpCodes.Ldarg_0); a.Emit(OpCodes.Brtrue, done);
        a.Emit(OpCodes.Ldsfld, readFailed); a.Emit(OpCodes.Brtrue, done);
        a.Emit(OpCodes.Ldc_I4_1); a.Emit(OpCodes.Stsfld, readFailed);
        a.Emit(OpCodes.Ldstr, "MacPort: Steam has not downloaded a cloud file (the game was not launched by Steam). Cloud uploads and deletes are disabled for this session.");
        a.Emit(OpCodes.Call, mod.ImportReference(log));
        a.Append(done); a.Emit(OpCodes.Ret);
        guard.Methods.Add(afterRead);
        // static bool AllowWrite(string path) { if (Environment.GetEnvironmentVariable("MACPORT_CLOUD_UPLOAD") != null) return true;
        //                            return !ReadFailed && !InDown; }
        var envGet = steamPlatform.Module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>()
            .First(r => r.DeclaringType.FullName == "System.Environment" && r.Name == "GetEnvironmentVariable" && r.Parameters.Count == 1);
        var strEndsWith = steamPlatform.Module.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>()
            .FirstOrDefault(r => r.DeclaringType.FullName == "System.String" && r.Name == "EndsWith" && r.Parameters.Count == 1
                                 && r.Parameters[0].ParameterType.FullName == "System.String");
        if (strEndsWith == null) throw new Exception("System.String.EndsWith(string) reference not found");
        var allow = new MethodDefinition("AllowWrite", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Boolean);
        allow.Parameters.Add(new ParameterDefinition(mod.TypeSystem.String));
        var w = allow.Body.GetILProcessor();
        var no = w.Create(OpCodes.Ldc_I4_0);
        // MACPORT_NO_CLOUD_UPLOAD=1 (for benchmark runs): the session's files must not reach the cloud
        w.Emit(OpCodes.Ldstr, "MACPORT_NO_CLOUD_UPLOAD"); w.Emit(OpCodes.Call, mod.ImportReference(envGet)); w.Emit(OpCodes.Brtrue, no);
        // never push the server-side admin/ban lists from a client: the game rewrites them at startup, so a
        // fresh default would overwrite the real lists in the cloud
        foreach (var name in new[] { "Admins.json", "PlayerBans.json" })
        {
            w.Emit(OpCodes.Ldarg_0); w.Emit(OpCodes.Ldstr, name); w.Emit(OpCodes.Callvirt, mod.ImportReference(strEndsWith));
            w.Emit(OpCodes.Brtrue, no);
        }
        var notOverride = w.Create(OpCodes.Ldsfld, readFailed);
        w.Emit(OpCodes.Ldstr, "MACPORT_CLOUD_UPLOAD"); w.Emit(OpCodes.Call, mod.ImportReference(envGet));
        w.Emit(OpCodes.Brfalse, notOverride); w.Emit(OpCodes.Ldc_I4_1); w.Emit(OpCodes.Ret);
        w.Append(notOverride); w.Emit(OpCodes.Brtrue, no);
        w.Emit(OpCodes.Ldsfld, inDown); w.Emit(OpCodes.Brtrue, no);
        w.Emit(OpCodes.Ldc_I4_1); w.Emit(OpCodes.Ret);
        w.Append(no); w.Emit(OpCodes.Ret);
        guard.Methods.Add(allow);
        // static void Begin() { InDown = true; ReadFailed = false; }   static void End() { InDown = false; }
        var begin = new MethodDefinition("Begin", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Void);
        var bi = begin.Body.GetILProcessor();
        bi.Emit(OpCodes.Ldc_I4_1); bi.Emit(OpCodes.Stsfld, inDown); bi.Emit(OpCodes.Ldc_I4_0); bi.Emit(OpCodes.Stsfld, readFailed); bi.Emit(OpCodes.Ret);
        guard.Methods.Add(begin);
        var end = new MethodDefinition("End", MethodAttributes.Public | MethodAttributes.Static, mod.TypeSystem.Void);
        var ei = end.Body.GetILProcessor();
        ei.Emit(OpCodes.Ldc_I4_0); ei.Emit(OpCodes.Stsfld, inDown); ei.Emit(OpCodes.Ret);
        guard.Methods.Add(end);
        // static List<string> AfterList(List<string> l) { if (l.Count == 0 && !ReadFailed) { ReadFailed = true; Debug.Log(msg2); } return l; }
        var getCloudFiles = steamPlatform.Methods.First(m => m.Name == "GetCloudFiles");
        var listType = getCloudFiles.ReturnType;
        var getCount = new MethodReference("get_Count", mod.TypeSystem.Int32, listType) { HasThis = true };
        var afterList = new MethodDefinition("AfterList", MethodAttributes.Public | MethodAttributes.Static, listType);
        afterList.Parameters.Add(new ParameterDefinition(listType));
        var li = afterList.Body.GetILProcessor();
        var listDone = li.Create(OpCodes.Ldarg_0);
        li.Emit(OpCodes.Ldarg_0); li.Emit(OpCodes.Callvirt, getCount); li.Emit(OpCodes.Brtrue, listDone);
        li.Emit(OpCodes.Ldsfld, readFailed); li.Emit(OpCodes.Brtrue, listDone);
        li.Emit(OpCodes.Ldc_I4_1); li.Emit(OpCodes.Stsfld, readFailed);
        li.Emit(OpCodes.Ldstr, "MacPort: Steam reports no cloud files yet (it has not synced for this session). Cloud uploads are disabled for this session; set MACPORT_CLOUD_UPLOAD=1 if your cloud is really empty.");
        li.Emit(OpCodes.Call, mod.ImportReference(log));
        li.Append(listDone); li.Emit(OpCodes.Ret);
        guard.Methods.Add(afterList);
        mod.Types.Add(guard);
        {
            var gl = getCloudFiles.Body.GetILProcessor();
            foreach (var ret in getCloudFiles.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                gl.InsertBefore(ret, gl.Create(OpCodes.Call, afterList));
        }
        foreach (var m in steamPlatform.Methods.Where(m => m.Name == "CloudRead"))
        {
            var cil = m.Body.GetILProcessor();
            foreach (var ret in m.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                cil.InsertBefore(ret, cil.Create(OpCodes.Call, afterRead));
        }
        foreach (var m in steamPlatform.Methods.Where(m => m.Name == "CloudWrite" || m.Name == "CloudDelete"))
        {
            var cil = m.Body.GetILProcessor();
            var first = m.Body.Instructions[0];
            cil.InsertBefore(first, cil.Create(OpCodes.Ldarg_1));  // the path
            cil.InsertBefore(first, cil.Create(OpCodes.Call, allow));
            cil.InsertBefore(first, cil.Create(OpCodes.Brtrue, first));
            cil.InsertBefore(first, cil.Create(OpCodes.Ldc_I4_0));
            cil.InsertBefore(first, cil.Create(OpCodes.Ret));
        }
        // CloudSyncDown becomes: Begin(); CloudSyncDown_inner(); End();  (no handler edits: if it throws, writes stay blocked)
        var orig = steamPlatform.Methods.First(m => m.Name == "CloudSyncDown" && m.Parameters.Count == 0);
        var wrapper = new MethodDefinition("CloudSyncDown", orig.Attributes, orig.ReturnType);
        orig.Name = "CloudSyncDown_MacPortInner";
        orig.Attributes = (orig.Attributes & ~(MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot
            | MethodAttributes.Public | MethodAttributes.Abstract)) | MethodAttributes.Private;
        var wi = wrapper.Body.GetILProcessor();
        wi.Emit(OpCodes.Call, begin); wi.Emit(OpCodes.Ldarg_0); wi.Emit(OpCodes.Call, orig); wi.Emit(OpCodes.Call, end); wi.Emit(OpCodes.Ret);
        steamPlatform.Methods.Add(wrapper);
        patchedCloud = true;
    }
    if (patched || patchedNet || patchedRgb || patchedLogin > 0 || patchedCloud) asm.Write();
}
Console.WriteLine(patchedNet ? "patched NetworkingManager.NetImplInit (PlayFab Party disabled)" : "NetImplInit: no PlayFabPartyNetworking ctor found (already patched?)");
Console.WriteLine(patched ? "patched Manager.EarlyInit (Harmony PatchAll removed)" : "Manager.EarlyInit: no PatchAll call found (already patched?)");

Console.WriteLine(patchedLogin > 0 ? $"patched SteamPlatform.isLoggedOn reads ({patchedLogin}) -> live SteamClient.IsLoggedOn" : "SteamPlatform: no isLoggedOn field reads found (already patched?)");
Console.WriteLine(patchedCloud ? "patched SteamPlatform cloud guard (no writes during CloudSyncDown or after a failed read)" : "SteamPlatform: cloud guard already present or CloudRead not found");
Console.WriteLine(patchedRgb ? "patched RGBManager.Init (CgSDK disabled)" : "RGBManager.Init: no CgSDK.Initialize call found (already patched?)");

// ---- 7. Render pipeline trace in PugRP.dll (diagnostic, inert unless MACPORT_TRACE_RP is set at run time)
string rpPath = Path.Combine(managed, "PugRP.dll");
bool patchedTrace = false;
if (File.Exists(rpPath))
{
    using var rp = AssemblyDefinition.ReadAssembly(rpPath, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
    var rmod = rp.MainModule;
    var drawLight = rmod.GetTypes().FirstOrDefault(t => t.FullName == "Pug.RP.PugRP")?.Methods.FirstOrDefault(m => m.Name == "DrawDeferredLight");
    if (drawLight != null && !rmod.Types.Any(t => t.FullName == "MacPort.RpTrace"))
    {
        var debugLog = rmod.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
            .Select(i => i.Operand).OfType<MethodReference>()
            .FirstOrDefault(r => r.DeclaringType.FullName == "UnityEngine.Debug" && r.Name == "Log" && r.Parameters.Count == 1);
        if (debugLog == null) throw new Exception("UnityEngine.Debug.Log reference not found in PugRP.dll");
        var strT = rmod.TypeSystem.String;
        var envT = new TypeReference("System", "Environment", rmod, rmod.TypeSystem.CoreLibrary);
        var getEnv = new MethodReference("GetEnvironmentVariable", strT, envT) { Parameters = { new ParameterDefinition(strT) } };
        var getStack = new MethodReference("get_StackTrace", strT, envT);
        var concat4 = new MethodReference("Concat", strT, strT) { Parameters = { new ParameterDefinition(strT), new ParameterDefinition(strT), new ParameterDefinition(strT), new ParameterDefinition(strT) } };
        var concat3 = new MethodReference("Concat", strT, strT) { Parameters = { new ParameterDefinition(strT), new ParameterDefinition(strT), new ParameterDefinition(strT) } };
        var intToString = new MethodReference("ToString", strT, rmod.TypeSystem.Int32) { HasThis = true };
        var boolToString = new MethodReference("ToString", strT, rmod.TypeSystem.Boolean) { HasThis = true };

        var trace = new TypeDefinition("MacPort", "RpTrace", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, rmod.TypeSystem.Object);
        var count = new FieldDefinition("Count", FieldAttributes.Public | FieldAttributes.Static, rmod.TypeSystem.Int32);
        trace.Fields.Add(count);
        // static void DeferredLight(int passes, bool volumetric) { if (Count >= 16) return;
        //   if (Environment.GetEnvironmentVariable("MACPORT_TRACE_RP") == null) { Count = 16; return; }
        //   Count++; Debug.Log(string.Concat(string.Concat("MacPort trace: DrawDeferredLight passes=", passes.ToString(), " volumetric=", volumetric.ToString()), "\n", Environment.StackTrace)); }
        var m = new MethodDefinition("DeferredLight", MethodAttributes.Public | MethodAttributes.Static, rmod.TypeSystem.Void);
        m.Parameters.Add(new ParameterDefinition("passes", ParameterAttributes.None, rmod.TypeSystem.Int32));
        m.Parameters.Add(new ParameterDefinition("volumetric", ParameterAttributes.None, rmod.TypeSystem.Boolean));
        var w = m.Body.GetILProcessor();
        var ret = w.Create(OpCodes.Ret);
        var checkEnv = w.Create(OpCodes.Ldstr, "MACPORT_TRACE_RP");
        w.Emit(OpCodes.Ldsfld, count); w.Emit(OpCodes.Ldc_I4, 16); w.Emit(OpCodes.Blt, checkEnv); w.Emit(OpCodes.Ret);
        w.Append(checkEnv); w.Emit(OpCodes.Call, getEnv);
        var enabled = w.Create(OpCodes.Ldsfld, count);
        w.Emit(OpCodes.Brtrue, enabled);
        w.Emit(OpCodes.Ldc_I4, 16); w.Emit(OpCodes.Stsfld, count); w.Emit(OpCodes.Ret);
        w.Append(enabled); w.Emit(OpCodes.Ldc_I4_1); w.Emit(OpCodes.Add); w.Emit(OpCodes.Stsfld, count);
        w.Emit(OpCodes.Ldstr, "MacPort trace: DrawDeferredLight passes=");
        w.Emit(OpCodes.Ldarga_S, m.Parameters[0]); w.Emit(OpCodes.Call, intToString);
        w.Emit(OpCodes.Ldstr, " volumetric=");
        w.Emit(OpCodes.Ldarga_S, m.Parameters[1]); w.Emit(OpCodes.Call, boolToString);
        w.Emit(OpCodes.Call, concat4);
        w.Emit(OpCodes.Ldstr, "\n"); w.Emit(OpCodes.Call, getStack); w.Emit(OpCodes.Call, concat3);
        w.Emit(OpCodes.Call, rmod.ImportReference(debugLog));
        w.Append(ret);
        trace.Methods.Add(m);
        rmod.Types.Add(trace);

        var first = drawLight.Body.Instructions[0];
        var dl = drawLight.Body.GetILProcessor();
        dl.InsertBefore(first, dl.Create(OpCodes.Ldarg_1));   // passes (enum, int32 underlying)
        dl.InsertBefore(first, dl.Create(OpCodes.Ldarg_2));   // isVolumetricInput
        dl.InsertBefore(first, dl.Create(OpCodes.Call, m));
        patchedTrace = true;
        rp.Write();
    }
}
// ---- 8. Per-frame probe call (diagnostic helper MacPortRpProbe.dll must sit next to the game's assemblies)
string probePath = Path.Combine(managed, "MacPortRpProbe.dll");
bool patchedProbe = false;
if (File.Exists(rpPath) && File.Exists(probePath))
{
    using var probeAsm = AssemblyDefinition.ReadAssembly(probePath, new ReaderParameters { AssemblyResolver = resolver });
    var tick = probeAsm.MainModule.GetType("MacPort.RpProbe").Methods.First(m => m.Name == "Tick");
    using var rp2 = AssemblyDefinition.ReadAssembly(rpPath, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
    var render = rp2.MainModule.GetTypes().FirstOrDefault(t => t.FullName == "Pug.RP.CameraRender")?.Methods.FirstOrDefault(m => m.Name == "Render");
    var tickRef = render == null ? null : rp2.MainModule.ImportReference(tick);
    if (render != null && !render.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "Tick" && mr.DeclaringType.Name == "RpProbe"))
    {
        var rpil = render.Body.GetILProcessor();
        rpil.InsertBefore(render.Body.Instructions[0], rpil.Create(OpCodes.Call, tickRef));
        patchedProbe = true;
        rp2.Write();
    }
}
// ---- 9. Volumetric blur flag hook (A/B switch MACPORT_NOBLUR, logged under MACPORT_PROBE)
bool patchedBlur = false;
if (File.Exists(rpPath) && File.Exists(probePath))
{
    using var probeAsm2 = AssemblyDefinition.ReadAssembly(probePath, new ReaderParameters { AssemblyResolver = resolver });
    var blurFlag = probeAsm2.MainModule.GetType("MacPort.RpProbe").Methods.First(m => m.Name == "BlurFlag");
    using var rp3 = AssemblyDefinition.ReadAssembly(rpPath, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
    var late = rp3.MainModule.GetTypes().FirstOrDefault(t => t.FullName == "Pug.RP.VolumetricLightRenderFeature")?.Methods.FirstOrDefault(m => m.Name == "ExecuteLate");
    if (late != null && !late.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "BlurFlag"))
    {
        var ins = late.Body.Instructions;
        for (int i = 0; i < ins.Count; i++)
        {
            if (ins[i].OpCode == OpCodes.Cgt && ins[i - 1].OpCode == OpCodes.Ldsfld && ins[i - 1].Operand.ToString()!.Contains("Epsilon"))
            {
                late.Body.GetILProcessor().InsertAfter(ins[i], late.Body.GetILProcessor().Create(OpCodes.Call, rp3.MainModule.ImportReference(blurFlag)));
                patchedBlur = true;
                break;
            }
        }
        if (patchedBlur) rp3.Write();
    }
}
Console.WriteLine(patchedBlur ? "patched VolumetricLightRenderFeature.ExecuteLate (blur flag hook)" : "blur flag hook: already present or pattern not found");
Console.WriteLine(patchedProbe ? "patched CameraRender.Render (probe call, enabled by MACPORT_PROBE)" : "probe call: already present, or probe/PugRP assembly not found");
Console.WriteLine(patchedTrace ? "patched PugRP.PugRP.DrawDeferredLight (render trace, enabled by MACPORT_TRACE_RP)" : "PugRP trace: already present or DrawDeferredLight not found");

// ---- 10. Compute dispatch hooks: retarget calls to CommandBuffer.DispatchCompute / ComputeShader.Dispatch to MacPort.RpProbe wrappers
// (kill switch MACPORT_COMPUTE_SKIP, logging MACPORT_COMPUTE_LOG). Wrapper = static method, same name family, 'this' as first parameter.
int hooked = 0;
if (File.Exists(probePath))
{
    using var pa = AssemblyDefinition.ReadAssembly(probePath, new ReaderParameters { AssemblyResolver = resolver });
    var probeType = pa.MainModule.GetType("MacPort.RpProbe");
    string Sig(IEnumerable<string> ps) => string.Join(",", ps);
    // wrapper signature -> wrapper, keyed by "Declaring::Name(params)" of the original
    var wrappers = new Dictionary<string, MethodDefinition>();
    foreach (var w2 in probeType.Methods.Where(x => x.IsStatic && x.Name.StartsWith("Dispatch")))
    {
        var ps = w2.Parameters.Select(x => x.ParameterType.FullName).ToList();
        string decl = ps[0];
        string orig = w2.Name == "Dispatch" || w2.Name == "DispatchIndirect" ? w2.Name : "DispatchCompute";
        wrappers[decl + "::" + orig + "(" + Sig(ps.Skip(1)) + ")"] = w2;
    }
    foreach (var dll in Directory.GetFiles(managed, "*.dll"))
    {
        string fn = Path.GetFileName(dll);
        if (fn.StartsWith("System") || fn.StartsWith("mscorlib") || fn.StartsWith("Mono.") || fn.StartsWith("UnityEngine.") || fn.StartsWith("netstandard") || fn.StartsWith("MacPort") || fn.StartsWith("Facepunch")) continue;
        try
        {
            using var asm = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
            int local = 0;
            foreach (var type in asm.MainModule.GetTypes())
                foreach (var method in type.Methods.Where(x => x.HasBody))
                    foreach (var ins in method.Body.Instructions)
                    {
                        if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr) continue;
                        string dt = mr.DeclaringType.FullName;
                        if (dt != "UnityEngine.Rendering.CommandBuffer" && dt != "UnityEngine.ComputeShader") continue;
                        if (mr.Name != "DispatchCompute" && mr.Name != "Dispatch" && mr.Name != "DispatchIndirect") continue;
                        string key = dt + "::" + mr.Name + "(" + Sig(mr.Parameters.Select(x => x.ParameterType.FullName)) + ")";
                        if (!wrappers.TryGetValue(key, out var wrap)) { Console.WriteLine("  compute hook: no wrapper for " + key + " in " + fn); continue; }
                        ins.OpCode = OpCodes.Call;
                        ins.Operand = asm.MainModule.ImportReference(wrap);
                        local++;
                    }
            if (local > 0) { asm.Write(); hooked += local; Console.WriteLine("  compute hooks in " + fn + ": " + local); }
        }
        catch (Exception ex) { Console.WriteLine("  compute hook scan skipped " + fn + ": " + ex.Message); }
    }
}
Console.WriteLine("compute dispatch hooks retargeted this run: " + hooked + " (0 = already patched or none found)");

// ---- 11. The game's built-in benchmark caps itself at 30 fps (Manager.Update), which would hide every frame faster than
// 33 ms. The constant becomes a probe call: 30 as shipped, or MACPORT_BENCH_FPS (-1 = uncapped).
if (File.Exists(probePath))
{
    using var pa = AssemblyDefinition.ReadAssembly(probePath, new ReaderParameters { AssemblyResolver = resolver });
    var benchFps = pa.MainModule.GetType("MacPort.RpProbe").Methods.First(m => m.Name == "BenchFps");
    using var other = AssemblyDefinition.ReadAssembly(otherPath, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
    var update = other.MainModule.GetTypes().First(t => t.Name == "Manager").Methods.First(m => m.Name == "Update" && m.Parameters.Count == 0);
    var cap = update.Body.Instructions.FirstOrDefault(i => i.OpCode == OpCodes.Ldc_I4_S && i.Operand is sbyte v && v == 30
        && i.Next != null && i.Next.OpCode.Name.StartsWith("stloc"));
    if (cap != null)
    {
        cap.OpCode = OpCodes.Call; cap.Operand = other.MainModule.ImportReference(benchFps);
        other.Write();
        Console.WriteLine("patched Manager.Update (benchmark frame cap)");
    }
    else if (!update.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "BenchFps"))
        Console.WriteLine("warning: benchmark frame cap not found in Manager.Update");
}

// ---- 12. Save folder: every Application.persistentDataPath read goes to MacPort.Paths (see tools/rp-probe/Paths.cs)
if (File.Exists(probePath))
{
    using var pa = AssemblyDefinition.ReadAssembly(probePath, new ReaderParameters { AssemblyResolver = resolver });
    var dataPath = pa.MainModule.GetType("MacPort.Paths").Methods.First(m => m.Name == "PersistentDataPath");
    var needle = System.Text.Encoding.ASCII.GetBytes("get_persistentDataPath");
    int calls = 0; var changed = new List<string>();
    foreach (string dll in Directory.GetFiles(managed, "*.dll"))
    {
        string name = Path.GetFileName(dll);
        if (name.StartsWith("UnityEngine") || name == "MacPortRpProbe.dll" || File.ReadAllBytes(dll).AsSpan().IndexOf(needle) < 0) continue;
        using var asm = AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { ReadWrite = true, AssemblyResolver = resolver, ReadSymbols = false });
        int found = 0;
        foreach (var method in asm.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var ins in method.Body.Instructions)
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr && mr.Name == "get_persistentDataPath"
                    && mr.DeclaringType.FullName == "UnityEngine.Application")
                {
                    ins.Operand = asm.MainModule.ImportReference(dataPath);
                    found++;
                }
        if (found > 0) { asm.Write(); calls += found; changed.Add(name); }
    }
    // the save system (StandaloneFilesystem) reads it in Pug.Other; without that the game would keep using the old folder
    if (!changed.Contains("Pug.Other.dll")) { Console.Error.WriteLine("error: save folder call not found in Pug.Other.dll"); return 1; }
    Console.WriteLine($"patched save folder: {calls} calls in {string.Join(", ", changed)}");
}

// ---- 4. Facepunch.Steamworks: Posix assembly under the Win64 identity
string win64 = Path.Combine(managed, "Facepunch.Steamworks.Win64.dll");
if (File.Exists(posix))
{
    using var fp = AssemblyDefinition.ReadAssembly(posix, new ReaderParameters { ReadWrite = false });
    fp.Name.Name = "Facepunch.Steamworks.Win64";
    fp.MainModule.Name = "Facepunch.Steamworks.Win64.dll";
    fp.Write(win64);
    Console.WriteLine("Facepunch.Steamworks.Win64.dll <- Posix assembly (renamed)");
}
else Console.WriteLine("warning: Posix Facepunch assembly not found: " + posix);
return 0;
