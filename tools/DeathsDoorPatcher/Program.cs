using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace DeathsDoorPatcher;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: DeathsDoorPatcher <ManagedDir>");
            return 1;
        }

        string managedDir = Path.GetFullPath(args[0]);
        if (!Directory.Exists(managedDir))
        {
            Console.Error.WriteLine($"Managed directory not found: {managedDir}");
            return 1;
        }

        PatchAssemblyCSharpFirstpass(managedDir);
        PatchAssemblyCSharp(managedDir);
        PatchPostProcessing(managedDir);
        PatchInControl(managedDir);
        PatchTextMeshPro(managedDir);
        return 0;
    }

    private static AssemblyDefinition ReadAssembly(string path, string managedDir)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);
        return AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadWrite = false,
            InMemory = true,
        });
    }

    private static void SaveAssembly(AssemblyDefinition asm, string path)
    {
        string tmp = path + ".tmp";
        asm.Write(tmp);
        File.Move(tmp, path, overwrite: true);
    }

    private static void WidenShortBranches(MethodBody body)
    {
        foreach (var ins in body.Instructions)
        {
            if (ins.OpCode == OpCodes.Br_S) ins.OpCode = OpCodes.Br;
            else if (ins.OpCode == OpCodes.Brtrue_S) ins.OpCode = OpCodes.Brtrue;
            else if (ins.OpCode == OpCodes.Brfalse_S) ins.OpCode = OpCodes.Brfalse;
            else if (ins.OpCode == OpCodes.Beq_S) ins.OpCode = OpCodes.Beq;
            else if (ins.OpCode == OpCodes.Bne_Un_S) ins.OpCode = OpCodes.Bne_Un;
            else if (ins.OpCode == OpCodes.Ble_S) ins.OpCode = OpCodes.Ble;
            else if (ins.OpCode == OpCodes.Blt_S) ins.OpCode = OpCodes.Blt;
            else if (ins.OpCode == OpCodes.Bge_S) ins.OpCode = OpCodes.Bge;
            else if (ins.OpCode == OpCodes.Bgt_S) ins.OpCode = OpCodes.Bgt;
            else if (ins.OpCode == OpCodes.Ble_Un_S) ins.OpCode = OpCodes.Ble_Un;
            else if (ins.OpCode == OpCodes.Blt_Un_S) ins.OpCode = OpCodes.Blt_Un;
            else if (ins.OpCode == OpCodes.Bge_Un_S) ins.OpCode = OpCodes.Bge_Un;
            else if (ins.OpCode == OpCodes.Bgt_Un_S) ins.OpCode = OpCodes.Bgt_Un;
            else if (ins.OpCode == OpCodes.Leave_S) ins.OpCode = OpCodes.Leave;
        }
    }

    private static void MakeVoidNoOp(MethodDefinition m)
    {
        m.Body.Variables.Clear();
        m.Body.ExceptionHandlers.Clear();
        var il = m.Body.GetILProcessor();
        il.Clear();
        il.Emit(OpCodes.Ret);
    }

    private static void MakeBoolReturnFalse(MethodDefinition m)
    {
        m.Body.Variables.Clear();
        m.Body.ExceptionHandlers.Clear();
        var il = m.Body.GetILProcessor();
        il.Clear();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    private static void CollectTypes(IEnumerable<TypeDefinition> types, List<TypeDefinition> outList)
    {
        foreach (var t in types)
        {
            outList.Add(t);
            if (t.HasNestedTypes)
                CollectTypes(t.NestedTypes, outList);
        }
    }

    /// <summary>
    /// 1) Stub GOG Galaxy native plugin entrypoints in Assembly-CSharp-firstpass.dll so missing
    ///    GalaxyCSharpGlue.dll never throws DllNotFoundException while local achievements keep saving.
    /// </summary>
    private static void PatchAssemblyCSharpFirstpass(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "Assembly-CSharp-firstpass.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[DeathsDoorPatcher] Skipping firstpass patch (missing {dllPath})");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        int patched = 0;

        var targets = new (string TypeName, string[] Methods)[]
        {
            ("GalaxyManager", new[] { "OnEnable", "Update", "OnDisable", "OnApplicationQuit", "Init", "ListenersInit", "ListenersDispose", "SignInGalaxy", "SignInCredentials", "SignOut", "StartStatsAndAchievements", "ShutdownStatsAndAchievements", "ShutdownAllFeatureClasses" }),
            ("GogGalaxyManager", new[] { "Awake", "Update", "OnDestroy" }),
        };

        foreach (var (typeName, methods) in targets)
        {
            var type = asm.MainModule.GetType(typeName);
            if (type == null)
            {
                Console.Error.WriteLine($"[DeathsDoorPatcher] Warning: type {typeName} not found in Assembly-CSharp-firstpass.dll");
                continue;
            }
            foreach (string mname in methods)
            {
                var m = type.Methods.FirstOrDefault(x => x.Name == mname && x.HasBody && x.ReturnType.FullName == "System.Void");
                if (m == null) continue;
                MakeVoidNoOp(m);
                patched++;
            }
        }

        if (patched > 0)
        {
            SaveAssembly(asm, dllPath);
            Console.WriteLine($"[DeathsDoorPatcher] Stubbed {patched} GOG Galaxy methods in Assembly-CSharp-firstpass.dll");
        }
    }

    /// <summary>
    /// 2) Assembly-CSharp.dll:
    ///    - Wwise SWIG CopyTo(refType) null-guards on all Ak* types & nested types
    ///    - Handheld defaults in GameConfig.populateDefaultValues() (aa/ao/dof/reflections/chromatic=false, uinput=true)
    ///    - Bypass Screen.SetResolution() in GameConfig.Load() / ApplyConfig() and force InControlManager.useXInputExternal=false
    ///    - Inject DDPortRuntime.ApplyTier() reading DD_TIER (low/med/high) & DD_SHADOWS=1
    ///    - Guard PlanarRealtimeReflection.init() so low/med disable alwaysOn/titleScreen planar mirrors and high caps RT to 512
    /// </summary>
    private static void PatchAssemblyCSharp(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "Assembly-CSharp.dll");
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        string incontrolPath = Path.Combine(managedDir, "InControl.dll");
        if (!File.Exists(dllPath) || !File.Exists(corePath))
            throw new FileNotFoundException("Missing Assembly-CSharp.dll or UnityEngine.CoreModule.dll");

        using var coreAsm = ReadAssembly(corePath, managedDir);
        using var incontrolAsm = File.Exists(incontrolPath) ? ReadAssembly(incontrolPath, managedDir) : null;
        using var asm = ReadAssembly(dllPath, managedDir);
        var mod = asm.MainModule;
        bool modified = false;

        // 2a. Wwise SWIG CopyTo null-guards
        int akPatched = 0;
        var allTypes = new List<TypeDefinition>();
        CollectTypes(mod.Types, allTypes);
        foreach (var type in allTypes)
        {
            if (!type.Name.StartsWith("Ak", StringComparison.Ordinal) &&
                !type.FullName.StartsWith("Ak", StringComparison.Ordinal))
                continue;

            foreach (var m in type.Methods.Where(m =>
                         m.Name == "CopyTo" &&
                         m.HasBody &&
                         !m.IsStatic &&
                         m.Parameters.Count == 1 &&
                         !m.Parameters[0].ParameterType.IsValueType))
            {
                if (m.Body.Instructions.Count >= 3 &&
                    m.Body.Instructions[0].OpCode == OpCodes.Ldarg_1 &&
                    (m.Body.Instructions[1].OpCode == OpCodes.Brtrue || m.Body.Instructions[1].OpCode == OpCodes.Brtrue_S) &&
                    m.Body.Instructions[2].OpCode == OpCodes.Ret)
                    continue;

                var il = m.Body.GetILProcessor();
                var first = m.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                akPatched++;
                modified = true;
            }
        }
        Console.WriteLine($"[DeathsDoorPatcher] Patched {akPatched} Wwise CopyTo() null-guards in Assembly-CSharp.dll");

        // 2b. Inject DDPortRuntime.{IsHighTier,ApplyTier,ReleaseVisualMeshCpuCopies,OnSceneSettled}
        var (applyTierMethod, onSceneSettledMethod, optSceneMethod) = EnsureDDPortRuntime(mod, coreAsm, managedDir);
        modified = true;

        // 2c. GameConfig patches
        var gcType = mod.GetType("GameConfig");
        var cfgType = gcType?.NestedTypes.FirstOrDefault(t => t.Name == "Config");
        var gcField = gcType?.Fields.FirstOrDefault(f => f.Name == "gameConfig");
        var screenType = coreAsm.MainModule.GetType("UnityEngine.Screen");
        var getCurRes = screenType?.Methods.FirstOrDefault(m => m.Name == "get_currentResolution" && m.Parameters.Count == 0);
        var setResMethods = screenType?.Methods.Where(m => m.Name == "SetResolution").ToList() ?? new List<MethodDefinition>();
        var useXInputField = incontrolAsm?.MainModule.GetType("InControl.InControlManager")?
            .Fields.FirstOrDefault(f => f.Name == "useXInputExternal");

        if (gcType != null && cfgType != null && gcField != null)
        {
            // populateDefaultValues: force aa/ao/dof/reflections/chromatic=false, uinput=true
            var pop = gcType.Methods.FirstOrDefault(m => m.Name == "populateDefaultValues" && m.HasBody);
            if (pop != null)
            {
                var il = pop.Body.GetILProcessor();
                WidenShortBranches(pop.Body);
                var retIns = pop.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                var boolFields = new (string Name, bool Val)[]
                {
                    ("aa", false),
                    ("ao", false),
                    ("dof", false),
                    ("reflections", false),
                    ("chromatic", false),
                    ("uinput", true),
                };
                foreach (var (fname, val) in boolFields)
                {
                    var f = cfgType.Fields.FirstOrDefault(x => x.Name == fname);
                    if (f == null) continue;
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldsfld, gcField));
                    il.InsertBefore(retIns, il.Create(val ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Stfld, f));
                }
                var setReflM = mod.GetType("PlanarRealtimeReflection")?.Methods
                    .FirstOrDefault(m => m.Name == "SetGameConfigReflections" && m.Parameters.Count == 1);
                if (setReflM != null)
                {
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Call, setReflM));
                }
                for (int i = 0; i < pop.Body.Instructions.Count; i++)
                {
                    var ins = pop.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Callvirt && ins.Operand is MethodReference mr &&
                        (mr.Name == "GetAAState" || mr.Name == "GetAOState" || mr.Name == "GetDofState"))
                    {
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        il.InsertAfter(ins, il.Create(OpCodes.Ldc_I4_0));
                        i++;
                    }
                }
                WidenShortBranches(pop.Body);
                Console.WriteLine("[DeathsDoorPatcher] Patched GameConfig.populateDefaultValues() handheld defaults");
                modified = true;
            }

            // Neutralize Screen.SetResolution(...) inside GameConfig.Load() and GameConfig.ApplyConfig()
            foreach (string mname in new[] { "Load", "ApplyConfig" })
            {
                var gm = gcType.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (gm == null) continue;
                WidenShortBranches(gm.Body);
                int nopCount = ReplaceScreenSetResolutionCalls(gm);
                var il = gm.Body.GetILProcessor();
                var retIns = gm.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);

                // Sync gameConfig.resolution = Screen.currentResolution
                var resField = cfgType.Fields.FirstOrDefault(f => f.Name == "resolution");
                if (resField != null && getCurRes != null)
                {
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldsfld, gcField));
                    il.InsertBefore(retIns, il.Create(OpCodes.Call, mod.ImportReference(getCurRes)));
                    il.InsertBefore(retIns, il.Create(OpCodes.Stfld, resField));
                }

                // Force InControlManager.useXInputExternal = false
                if (mname == "Load" && useXInputField != null)
                {
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Stsfld, mod.ImportReference(useXInputField)));
                }

                // Disable chromatic aberration if false? Also ApplyTier()
                il.InsertBefore(retIns, il.Create(OpCodes.Call, applyTierMethod));
                WidenShortBranches(gm.Body);

                Console.WriteLine($"[DeathsDoorPatcher] Patched GameConfig.{mname}() (neutralized {nopCount} SetResolution calls + ApplyTier)");
                modified = true;
            }

            // Also honor gameConfig.chromatic in ApplyConfig (original hardcodes SetChromaticValue(0.03f)!)
            var applyCfg = gcType.Methods.FirstOrDefault(m => m.Name == "ApplyConfig" && m.HasBody);
            if (applyCfg != null)
            {
                var chromField = cfgType.Fields.FirstOrDefault(f => f.Name == "chromatic");
                if (chromField != null)
                {
                    WidenShortBranches(applyCfg.Body);
                    var instrs = applyCfg.Body.Instructions;
                    for (int i = 1; i < instrs.Count; i++)
                    {
                        if (instrs[i].OpCode == OpCodes.Callvirt &&
                            instrs[i].Operand is MethodReference mr &&
                            mr.Name == "SetChromaticValue" &&
                            instrs[i - 1].OpCode == OpCodes.Ldc_R4)
                        {
                            var il = applyCfg.Body.GetILProcessor();
                            var loadConst = instrs[i - 1];
                            var callIns = instrs[i];
                            var lblZero = il.Create(OpCodes.Ldc_R4, 0f);
                            var lblCall = callIns;
                            var lblAfter = il.Create(OpCodes.Br, lblCall);
                            il.InsertBefore(loadConst, il.Create(OpCodes.Ldsfld, gcField));
                            il.InsertBefore(loadConst, il.Create(OpCodes.Ldfld, chromField));
                            il.InsertBefore(loadConst, il.Create(OpCodes.Brfalse, lblZero));
                            il.InsertAfter(loadConst, lblAfter);
                            il.InsertAfter(lblAfter, lblZero);
                            Console.WriteLine("[DeathsDoorPatcher] Wired GameConfig.chromatic into SetChromaticValue()");
                            break;
                        }
                    }
                    WidenShortBranches(applyCfg.Body);
                }
            }
        }

        // 2d. Guard PlanarRealtimeReflection.init()
        var prrType = mod.GetType("PlanarRealtimeReflection");
        var prrInit = prrType?.Methods.FirstOrDefault(m => m.Name == "init" && m.HasBody);
        if (prrType != null && prrInit != null)
        {
            var alwaysOnF = prrType.Fields.FirstOrDefault(f => f.Name == "alwaysOn");
            var titleScreenF = prrType.Fields.FirstOrDefault(f => f.Name == "titleScreen");
            var isEnabledF = prrType.Fields.FirstOrDefault(f => f.Name == "isEnabled");
            var texResF = prrType.Fields.FirstOrDefault(f => f.Name == "m_TextureResolution");
            var setValM = prrType.Methods.FirstOrDefault(m => m.Name == "SetReflectionValue" && m.Parameters.Count == 1);
            var getBoolM = gcType?.Methods.FirstOrDefault(m => m.Name == "GetBool" && m.Parameters.Count == 1);
            var isHighM = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "IsHighTier");

            if (alwaysOnF != null && titleScreenF != null && isEnabledF != null &&
                texResF != null && setValM != null && getBoolM != null && isHighM != null)
            {
                WidenShortBranches(prrInit.Body);
                var il = prrInit.Body.GetILProcessor();
                var retIns = prrInit.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);

                // Replace final ret with nop? No: jump to a fresh trailing ret so any original
                // branch targeting retIns stays on its exact original semantic (returning early).
                var firstCap = il.Create(OpCodes.Ldarg_0);
                var skipCap = il.Create(OpCodes.Call, isHighM);
                var checkRefl = il.Create(OpCodes.Ldstr, "reflections");
                var earlyRet = il.Create(OpCodes.Ret);
                var finalRet = retIns;

                // Insert BEFORE finalRet AND redirect only nothing? Better: check if didInit return!
                // Even safer: if original `if (didInit) return;` branches to `retIns`, leave `retIns`
                // as the early exit only if we emit our guard RIGHT BEFORE `retIns`? NO — that would
                // make `if (didInit) return;` jump INTO our guard!
                // Instead, use a fresh `origRet` for early returns by rewriting branches -> `finalRet`,
                // OR simply put our guard at the VERY END after `if (didInit) return;`?
                // Wait: putting our guard right at the top BEFORE `if (didInit)` is clean, idempotent,
                // and NEVER touches any branch target in the method body!
                var firstOrig = prrInit.Body.Instructions[0];
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldfld, texResF));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldc_I4, 512));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ble, skipCap));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldc_I4, 512));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Stfld, texResF));

                il.InsertBefore(firstOrig, skipCap);
                il.InsertBefore(firstOrig, il.Create(OpCodes.Brtrue, firstOrig));
                il.InsertBefore(firstOrig, checkRefl);
                il.InsertBefore(firstOrig, il.Create(OpCodes.Call, getBoolM));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Brtrue, firstOrig));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Stfld, alwaysOnF));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Stfld, titleScreenF));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(firstOrig, il.Create(OpCodes.Stfld, isEnabledF));
                WidenShortBranches(prrInit.Body);

                Console.WriteLine("[DeathsDoorPatcher] Guarded PlanarRealtimeReflection.init() (cap 512; disable alwaysOn/titleScreen on low/med when reflections=false)");
                modified = true;
            }
        }

        // 2e. Silence Buttons.DebugLogging() (spams 4 Debug.Log lines + string concats every frame!)
        var buttonsType = mod.GetType("Buttons");
        var dbgLog = buttonsType?.Methods.FirstOrDefault(m => m.Name == "DebugLogging" && m.HasBody && m.ReturnType.FullName == "System.Void");
        if (dbgLog != null)
        {
            MakeVoidNoOp(dbgLog);
            Console.WriteLine("[DeathsDoorPatcher] Silenced Buttons.DebugLogging() per-frame log spam");
            modified = true;
        }

        // 2f. Wire EnvironmentMeshControl.moveColliders() + GenerateMeshColliders() to free visual mesh CPU copies
        var physPath = Path.Combine(managedDir, "UnityEngine.PhysicsModule.dll");
        if (File.Exists(physPath))
        {
            using var physAsm = ReadAssembly(physPath, managedDir);
            var mcType = physAsm.MainModule.GetType("UnityEngine.MeshCollider");
            var setMcMesh = mod.ImportReference(mcType.Methods.First(m => m.Name == "set_sharedMesh" && m.Parameters.Count == 1));
            var emcType = mod.GetType("EnvironmentMeshControl");
            var moveCol = emcType?.Methods.FirstOrDefault(m => m.Name == "moveColliders" && m.HasBody);
            if (moveCol != null)
            {
                WidenShortBranches(moveCol.Body);
                var il = moveCol.Body.GetILProcessor();
                int cleared = 0;
                for (int i = 0; i < moveCol.Body.Instructions.Count; i++)
                {
                    var ins = moveCol.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Object" &&
                        mr.Name == "Destroy" && mr.Parameters.Count == 1)
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Dup));
                        il.InsertBefore(ins, il.Create(OpCodes.Ldnull));
                        il.InsertBefore(ins, il.Create(OpCodes.Callvirt, setMcMesh));
                        i += 3;
                        cleared++;
                    }
                }
                WidenShortBranches(moveCol.Body);
                Console.WriteLine($"[DeathsDoorPatcher] Cleared sharedMesh before Destroy() in EnvironmentMeshControl.moveColliders() ({cleared} site(s))");
                modified = true;
            }
            var genCol = emcType?.Methods.FirstOrDefault(m => m.Name == "GenerateMeshColliders" && m.HasBody);
            if (genCol != null)
            {
                WidenShortBranches(genCol.Body);
                var il = genCol.Body.GetILProcessor();
                int hooked = 0;
                for (int i = 0; i < genCol.Body.Instructions.Count; i++)
                {
                    var ins = genCol.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference fr && fr.Name == "generated")
                    {
                        il.InsertAfter(ins, il.Create(OpCodes.Call, onSceneSettledMethod));
                        hooked++;
                        break;
                    }
                }
                WidenShortBranches(genCol.Body);
                Console.WriteLine($"[DeathsDoorPatcher] Hooked OnSceneSettled() into EnvironmentMeshControl.GenerateMeshColliders() ({hooked} site(s))");
                modified = true;
            }
        }

        // 2g. Wire GameSceneManager.Start() / OnSceneLoaded() (OptimizeSceneCamerasAndNpcs + UnloadUnusedAssets) & Update() (OnSceneSettled)
        var gsmType = mod.GetType("GameSceneManager");
        var unloadUnusedDef = coreAsm.MainModule.GetType("UnityEngine.Resources")?
            .Methods.FirstOrDefault(m => m.Name == "UnloadUnusedAssets" && m.Parameters.Count == 0);
        if (gsmType != null && unloadUnusedDef != null)
        {
            var gsmStart = gsmType.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
            if (gsmStart != null)
            {
                WidenShortBranches(gsmStart.Body);
                var sil = gsmStart.Body.GetILProcessor();
                foreach (var ret in gsmStart.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = optSceneMethod;
                    sil.InsertAfter(ret, sil.Create(OpCodes.Ret));
                }
                WidenShortBranches(gsmStart.Body);
                Console.WriteLine("[DeathsDoorPatcher] Hooked OptimizeSceneCamerasAndNpcs() into GameSceneManager.Start()");
                modified = true;
            }
            var unloadUnusedRef = mod.ImportReference(unloadUnusedDef);
            var onLoaded = gsmType.Methods.FirstOrDefault(m => m.Name == "OnSceneLoaded" && m.HasBody);
            if (onLoaded != null)
            {
                WidenShortBranches(onLoaded.Body);
                var il = onLoaded.Body.GetILProcessor();
                int hooked = 0;
                for (int i = 0; i < onLoaded.Body.Instructions.Count; i++)
                {
                    var ins = onLoaded.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "System.GC" && mr.Name == "Collect")
                    {
                        il.InsertBefore(ins, il.Create(OpCodes.Call, unloadUnusedRef));
                        il.InsertBefore(ins, il.Create(OpCodes.Pop));
                        i += 2;
                        hooked++;
                    }
                }
                foreach (var ret in onLoaded.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = optSceneMethod;
                    il.InsertAfter(ret, il.Create(OpCodes.Ret));
                }
                WidenShortBranches(onLoaded.Body);
                Console.WriteLine($"[DeathsDoorPatcher] Added UnloadUnusedAssets() ({hooked} site(s)) + OptimizeSceneCamerasAndNpcs() in GameSceneManager.OnSceneLoaded()");
                modified = true;
            }
            var gsmUpdate = gsmType.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            if (gsmUpdate != null)
            {
                WidenShortBranches(gsmUpdate.Body);
                var il = gsmUpdate.Body.GetILProcessor();
                int hooked = 0;
                for (int i = 0; i < gsmUpdate.Body.Instructions.Count; i++)
                {
                    var ins = gsmUpdate.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference fr && fr.Name == "justLoadedCheckRoom")
                    {
                        il.InsertAfter(ins, il.Create(OpCodes.Call, onSceneSettledMethod));
                        hooked++;
                        break;
                    }
                }
                WidenShortBranches(gsmUpdate.Body);
                Console.WriteLine($"[DeathsDoorPatcher] Hooked OnSceneSettled() into GameSceneManager.Update() ({hooked} site(s))");
                modified = true;
            }
        }

        // 2g-bis. Belt-and-suspenders: force AlwaysAnimate on Cutscene hierarchy Animators when triggered
        var restoreAnimTreeMethod = mod.GetType("DDPortRuntime")?.Methods
            .FirstOrDefault(m => m.Name == "RestoreAnimatorTree" && m.Parameters.Count == 1);
        var restoreDirMethod = mod.GetType("DDPortRuntime")?.Methods
            .FirstOrDefault(m => m.Name == "RestoreDirector" && m.Parameters.Count == 1);
        var csTrigger = mod.GetType("Cutscene")?.Methods
            .FirstOrDefault(m => m.Name == "Trigger" && m.HasBody);
        if (restoreAnimTreeMethod != null && csTrigger != null)
        {
            WidenShortBranches(csTrigger.Body);
            var cil = csTrigger.Body.GetILProcessor();
            var first = csTrigger.Body.Instructions[0];
            cil.InsertBefore(first, cil.Create(OpCodes.Ldarg_0));
            cil.InsertBefore(first, cil.Create(OpCodes.Call, restoreAnimTreeMethod));
            WidenShortBranches(csTrigger.Body);
            Console.WriteLine("[DeathsDoorPatcher] Hooked DDPortRuntime.RestoreAnimatorTree() into Cutscene.Trigger()");
            modified = true;
        }
        if (restoreDirMethod != null)
        {
            int pdPlayHooked = 0;
            foreach (var t in allTypes)
            {
                foreach (var m in t.Methods.Where(x => x.HasBody))
                {
                    var instrs = m.Body.Instructions;
                    bool mMod = false;
                    for (int i = 0; i < instrs.Count; i++)
                    {
                        var ins = instrs[i];
                        if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                            ins.Operand is MethodReference mr &&
                            mr.DeclaringType.FullName == "UnityEngine.Playables.PlayableDirector" &&
                            mr.Name == "Play" &&
                            mr.Parameters.Count == 0)
                        {
                            if (!mMod)
                            {
                                WidenShortBranches(m.Body);
                                mMod = true;
                            }
                            var origOp = ins.OpCode;
                            var origOperand = ins.Operand;
                            var pil = m.Body.GetILProcessor();
                            ins.OpCode = OpCodes.Dup;
                            ins.Operand = null;
                            var cRestore = pil.Create(OpCodes.Call, restoreDirMethod);
                            var cPlay = pil.Create(origOp, (MethodReference)origOperand);
                            pil.InsertAfter(ins, cRestore);
                            pil.InsertAfter(cRestore, cPlay);
                            i += 2;
                            pdPlayHooked++;
                        }
                    }
                    if (mMod)
                    {
                        WidenShortBranches(m.Body);
                        modified = true;
                    }
                }
            }
            Console.WriteLine($"[DeathsDoorPatcher] Hooked DDPortRuntime.RestoreDirector() before {pdPlayHooked} PlayableDirector.Play() site(s)");
        }

        // 2h. On-demand depth texture for FogRenderer + Switch culling + idle script elimination + Debug.Log strip
        if (PatchFogRendererDepthFlag(mod, coreAsm)) modified = true;
        if (PatchSwitchAndLowEndOptimizations(mod, coreAsm, managedDir)) modified = true;
        if (PatchIdleScriptsAndIK(mod, coreAsm, managedDir)) modified = true;
        if (StripDebugLogCalls(mod)) modified = true;

        if (modified)
            SaveAssembly(asm, dllPath);
    }

    private static int ReplaceScreenSetResolutionCalls(MethodDefinition m)
    {
        var instrs = m.Body.Instructions;
        var il = m.Body.GetILProcessor();
        int count = 0;
        for (int i = 0; i < instrs.Count; i++)
        {
            var ins = instrs[i];
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                ins.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "UnityEngine.Screen" &&
                mr.Name == "SetResolution")
            {
                int argc = mr.Parameters.Count;
                // Replace SetResolution(a, b, ...) with Pop * argc (keeping stack balanced)
                ins.OpCode = OpCodes.Pop;
                ins.Operand = null;
                for (int p = 1; p < argc; p++)
                {
                    il.InsertAfter(ins, il.Create(OpCodes.Pop));
                    i++;
                }
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// Inject DDPortRuntime { static bool IsHighTier(); static void ApplyTier(); } into Assembly-CSharp.dll.
    /// Reads DD_TIER ("low", "med", "high") and DD_SHADOWS ("1" to re-enable hard shadows on low tier).
    /// </summary>
    private static (MethodDefinition ApplyTier, MethodDefinition OnSceneSettled, MethodDefinition OptScene) EnsureDDPortRuntime(
        ModuleDefinition mod, AssemblyDefinition coreAsm, string managedDir)
    {
        var existing = mod.GetType("DDPortRuntime");
        if (existing != null)
            mod.Types.Remove(existing);

        var objType = mod.TypeSystem.Object;
        using var mscorlibAsm = ReadAssembly(Path.Combine(managedDir, "mscorlib.dll"), managedDir);
        var envDef = mscorlibAsm.MainModule.GetType("System.Environment");
        var getEnvRef = mod.ImportReference(envDef.Methods.First(m => m.Name == "GetEnvironmentVariable" && m.Parameters.Count == 1));
        var strDef = mscorlibAsm.MainModule.GetType("System.String");
        var strEqRef = mod.ImportReference(strDef.Methods.First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));

        var qsType = coreAsm.MainModule.GetType("UnityEngine.QualitySettings");
        var setPixelLights = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_pixelLightCount"));
        var setShadows = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_shadows"));
        var setShadowRes = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_shadowResolution"));
        var setShadowDist = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_shadowDistance"));
        var setLodBias = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_lodBias"));
        var setMaxLod = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_maximumLODLevel"));
        var setParticleRaycast = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_particleRaycastBudget"));
        var setSoftParticles = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_softParticles"));
        var setMasterTex = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_masterTextureLimit"));
        var setSkinWeights = mod.ImportReference(qsType.Methods.First(m => m.Name == "set_skinWeights" || m.Name == "set_blendWeights"));
        var timeType = coreAsm.MainModule.GetType("UnityEngine.Time");
        var setMaxDeltaTime = mod.ImportReference(timeType.Methods.First(m => m.Name == "set_maximumDeltaTime" && m.Parameters.Count == 1));
        var debugType = coreAsm.MainModule.GetType("UnityEngine.Debug");
        var getUnityLogger = mod.ImportReference(debugType.Methods.First(m => m.Name == "get_unityLogger" && m.Parameters.Count == 0));
        var iloggerType = coreAsm.MainModule.GetType("UnityEngine.ILogger");
        var setFilterLogType = mod.ImportReference(iloggerType.Methods.First(m => m.Name == "set_filterLogType" && m.Parameters.Count == 1));
        var gdsType = coreAsm.MainModule.GetType("UnityEngine.Experimental.Rendering.GraphicsDeviceSettings");
        var setPresentSync = gdsType != null
            ? mod.ImportReference(gdsType.Methods.First(m => m.Name == "set_waitForPresentSyncPoint"))
            : null;
        using var physEarlyAsm = ReadAssembly(Path.Combine(managedDir, "UnityEngine.PhysicsModule.dll"), managedDir);
        var setAutoSync = mod.ImportReference(physEarlyAsm.MainModule.GetType("UnityEngine.Physics")
            .Methods.First(m => m.Name == "set_autoSyncTransforms"));

        var rtType = new TypeDefinition(
            "",
            "DDPortRuntime",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            objType);

        // Cached static flag so per-frame callers (GroundSensor, CookieGenerator, etc.) never P/Invoke getenv()
        var isHighCacheField = new FieldDefinition(
            "_isHighCache",
            FieldAttributes.Private | FieldAttributes.Static,
            mod.TypeSystem.Int32); // 0 = uninit, 1 = false, 2 = true
        rtType.Fields.Add(isHighCacheField);

        // bool IsHighTier()
        var isHigh = new MethodDefinition(
            "IsHighTier",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Boolean);
        var hil = isHigh.Body.GetILProcessor();
        var lblHighCached = hil.Create(OpCodes.Ldsfld, isHighCacheField);
        var lblHighFalse = hil.Create(OpCodes.Ldc_I4_1);
        var lblHighStore = hil.Create(OpCodes.Stsfld, isHighCacheField);
        hil.Emit(OpCodes.Ldsfld, isHighCacheField);
        hil.Emit(OpCodes.Brtrue_S, lblHighCached);
        hil.Emit(OpCodes.Ldstr, "DD_TIER");
        hil.Emit(OpCodes.Call, getEnvRef);
        hil.Emit(OpCodes.Ldstr, "high");
        hil.Emit(OpCodes.Call, strEqRef);
        hil.Emit(OpCodes.Brfalse_S, lblHighFalse);
        hil.Emit(OpCodes.Ldc_I4_2);
        hil.Emit(OpCodes.Br_S, lblHighStore);
        hil.Append(lblHighFalse);
        hil.Append(lblHighStore);
        hil.Append(lblHighCached);
        hil.Emit(OpCodes.Ldc_I4_2);
        hil.Emit(OpCodes.Ceq);
        hil.Emit(OpCodes.Ret);
        rtType.Methods.Add(isHigh);

        // Cached static flag: true on DD_TIER=low unless DD_COOKIES=1 (strips Directional light cookies to kill full-scene ForwardAdd pass)
        var stripCookiesCacheField = new FieldDefinition(
            "_stripCookiesCache",
            FieldAttributes.Private | FieldAttributes.Static,
            mod.TypeSystem.Int32); // 0 = uninit, 1 = false, 2 = true
        rtType.Fields.Add(stripCookiesCacheField);

        var stripCookies = new MethodDefinition(
            "ShouldStripCookies",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Boolean);
        var scil = stripCookies.Body.GetILProcessor();
        var lblScCached = scil.Create(OpCodes.Ldsfld, stripCookiesCacheField);
        var lblScFalse = scil.Create(OpCodes.Ldc_I4_1);
        var lblScStore = scil.Create(OpCodes.Stsfld, stripCookiesCacheField);
        scil.Emit(OpCodes.Ldsfld, stripCookiesCacheField);
        scil.Emit(OpCodes.Brtrue, lblScCached);
        scil.Emit(OpCodes.Ldstr, "DD_TIER");
        scil.Emit(OpCodes.Call, getEnvRef);
        scil.Emit(OpCodes.Ldstr, "low");
        scil.Emit(OpCodes.Call, strEqRef);
        scil.Emit(OpCodes.Brfalse, lblScFalse);
        scil.Emit(OpCodes.Ldstr, "DD_COOKIES");
        scil.Emit(OpCodes.Call, getEnvRef);
        scil.Emit(OpCodes.Ldstr, "1");
        scil.Emit(OpCodes.Call, strEqRef);
        scil.Emit(OpCodes.Brtrue, lblScFalse);
        scil.Emit(OpCodes.Ldc_I4_2);
        scil.Emit(OpCodes.Br, lblScStore);
        scil.Append(lblScFalse);
        scil.Append(lblScStore);
        scil.Append(lblScCached);
        scil.Emit(OpCodes.Ldc_I4_2);
        scil.Emit(OpCodes.Ceq);
        scil.Emit(OpCodes.Ret);
        WidenShortBranches(stripCookies.Body);
        rtType.Methods.Add(stripCookies);

        // void ApplyTier()
        var apply = new MethodDefinition(
            "ApplyTier",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        apply.Body.Variables.Add(new VariableDefinition(mod.TypeSystem.String)); // local 0: tier
        apply.Body.InitLocals = true;
        var il = apply.Body.GetILProcessor();

        var lblCheckMed = il.Create(OpCodes.Ldloc_0);
        var lblHigh = il.Create(OpCodes.Ldc_I4_2);
        var lblLowShadowsOn = il.Create(OpCodes.Ldc_I4_1);
        var lblLowShadowsDone = il.Create(OpCodes.Ldc_I4_0);
        var lblMedShadowsOn = il.Create(OpCodes.Ldc_I4_1);
        var lblMedShadowsDone = il.Create(OpCodes.Ldc_I4_0);
        var lblDone = il.Create(OpCodes.Ret);

        // tier = Environment.GetEnvironmentVariable("DD_TIER");
        il.Emit(OpCodes.Ldstr, "DD_TIER");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Stloc_0);

        // if (tier == "low")
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ldstr, "low");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brfalse_S, lblCheckMed);

        var lblLowPixDef = il.Create(OpCodes.Ldc_I4_0);
        var lblLowPixSet = il.Create(OpCodes.Call, setPixelLights);
        il.Emit(OpCodes.Ldstr, "DD_PIXEL_LIGHTS");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brfalse, lblLowPixDef);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Br, lblLowPixSet);
        il.Append(lblLowPixDef);
        il.Append(lblLowPixSet);
        il.Emit(OpCodes.Ldstr, "DD_SHADOWS");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brtrue_S, lblLowShadowsOn);
        // shadows off
        il.Emit(OpCodes.Ldc_I4_0); // ShadowQuality.Disable
        il.Emit(OpCodes.Call, setShadows);
        il.Emit(OpCodes.Br_S, lblLowShadowsDone);
        // shadows hard low 45m
        il.Append(lblLowShadowsOn); // Ldc_I4_1 = ShadowQuality.HardOnly
        il.Emit(OpCodes.Call, setShadows);
        il.Emit(OpCodes.Ldc_I4_0); // ShadowResolution.Low
        il.Emit(OpCodes.Call, setShadowRes);
        il.Emit(OpCodes.Ldc_R4, 45f);
        il.Emit(OpCodes.Call, setShadowDist);

        il.Append(lblLowShadowsDone); // Ldc_I4_0
        il.Emit(OpCodes.Call, setSoftParticles);
        il.Emit(OpCodes.Ldc_R4, 0.5f);
        il.Emit(OpCodes.Call, setLodBias);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, setMaxLod);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Call, setParticleRaycast);
        // Low tier: SkinWeights.OneBone (1) halves CPU NEON skinning on _FORESTMOTHER_BOSS (5,345 verts / 139 bones)
        // and all enemies/spirits; override with DD_SKIN_WEIGHTS=2 if desired.
        var lblLowSkinOne = il.Create(OpCodes.Ldc_I4_1);
        var lblLowSkinSet = il.Create(OpCodes.Call, setSkinWeights);
        il.Emit(OpCodes.Ldstr, "DD_SKIN_WEIGHTS");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Ldstr, "2");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brfalse, lblLowSkinOne);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Br, lblLowSkinSet);
        il.Append(lblLowSkinOne);
        il.Append(lblLowSkinSet);
        // Cap maximumDeltaTime=0.04f on low tier (max 2 FixedUpdate steps/frame; keep authentic 50 Hz fixedDeltaTime=0.02f!)
        il.Emit(OpCodes.Ldc_R4, 0.04f);
        il.Emit(OpCodes.Call, setMaxDeltaTime);
        il.Emit(OpCodes.Ldc_I4_2); // All UI/logos/icons/fonts have mipCount=1 -> crisp UI while shrinking 3D world VRAM on 1 GB 4-core low tier
        il.Emit(OpCodes.Call, setMasterTex);
        il.Emit(OpCodes.Br, lblDone);

        // else if (tier == "med")
        il.Append(lblCheckMed);
        il.Emit(OpCodes.Ldstr, "med");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brfalse_S, lblHigh);

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, setPixelLights);
        il.Emit(OpCodes.Ldstr, "DD_SHADOWS");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brtrue_S, lblMedShadowsOn);
        // shadows off by default on 1 GB med tier (saves ~8 FBO switches + shadowmap VRAM)
        il.Emit(OpCodes.Ldc_I4_0); // ShadowQuality.Disable
        il.Emit(OpCodes.Call, setShadows);
        il.Emit(OpCodes.Br_S, lblMedShadowsDone);
        // shadows hard low 60m when DD_SHADOWS=1
        il.Append(lblMedShadowsOn); // Ldc_I4_1 = HardOnly
        il.Emit(OpCodes.Call, setShadows);
        il.Emit(OpCodes.Ldc_I4_0); // Low
        il.Emit(OpCodes.Call, setShadowRes);
        il.Emit(OpCodes.Ldc_R4, 60f);
        il.Emit(OpCodes.Call, setShadowDist);

        il.Append(lblMedShadowsDone); // Ldc_I4_0
        il.Emit(OpCodes.Call, setSoftParticles);
        il.Emit(OpCodes.Ldc_R4, 0.7f);
        il.Emit(OpCodes.Call, setLodBias);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, setMaxLod);
        il.Emit(OpCodes.Ldc_I4, 16);
        il.Emit(OpCodes.Call, setParticleRaycast);
        il.Emit(OpCodes.Ldc_I4_2); // TwoBones on med
        il.Emit(OpCodes.Call, setSkinWeights);
        il.Emit(OpCodes.Ldc_I4_2); // All 33 Font/SDF textures have mipCount=1 -> crisp UI while saving ~37 MB UMA RAM on 631 MB TSPS
        il.Emit(OpCodes.Call, setMasterTex);
        il.Emit(OpCodes.Br_S, lblDone);

        // else (high / default)
        il.Append(lblHigh); // Ldc_I4_2 (pixelLightCount = 2 cuts multi-light shadow FBO switches)
        il.Emit(OpCodes.Call, setPixelLights);
        il.Emit(OpCodes.Ldc_I4_1); // HardOnly
        il.Emit(OpCodes.Call, setShadows);
        il.Emit(OpCodes.Ldc_I4_1); // Medium
        il.Emit(OpCodes.Call, setShadowRes);
        il.Emit(OpCodes.Ldc_R4, 95f);
        il.Emit(OpCodes.Call, setShadowDist);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, setSoftParticles);
        il.Emit(OpCodes.Ldc_R4, 1.0f);
        il.Emit(OpCodes.Call, setLodBias);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, setMaxLod);
        il.Emit(OpCodes.Ldc_I4, 64);
        il.Emit(OpCodes.Call, setParticleRaycast);
        il.Emit(OpCodes.Ldc_I4_4); // FourBones on high
        il.Emit(OpCodes.Call, setSkinWeights);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, setMasterTex);

        il.Append(lblDone);
        // Replace final Ret with pipelining + Physics.autoSyncTransforms = false + silence Debug.Log/Warning unless DD_DEBUG_LOG=1
        var lblSkipLogFilter = il.Create(OpCodes.Nop);
        var lblFinalRet = il.Create(OpCodes.Ret);
        lblDone.OpCode = OpCodes.Ldc_I4_0;
        il.Emit(OpCodes.Call, setAutoSync);
        il.Emit(OpCodes.Ldstr, "DD_DEBUG_LOG");
        il.Emit(OpCodes.Call, getEnvRef);
        il.Emit(OpCodes.Ldstr, "1");
        il.Emit(OpCodes.Call, strEqRef);
        il.Emit(OpCodes.Brtrue, lblSkipLogFilter);
        il.Emit(OpCodes.Call, getUnityLogger);
        il.Emit(OpCodes.Ldc_I4_0); // LogType.Error (silences Log/Warning spam while keeping Error/Exception)
        il.Emit(OpCodes.Callvirt, setFilterLogType);
        il.Append(lblSkipLogFilter);
        if (setPresentSync != null)
        {
            il.Emit(OpCodes.Ldstr, "DD_PRESENT_SYNC");
            il.Emit(OpCodes.Call, getEnvRef);
            il.Emit(OpCodes.Ldstr, "begin");
            il.Emit(OpCodes.Call, strEqRef);
            il.Emit(OpCodes.Brtrue, lblFinalRet);
            il.Emit(OpCodes.Ldc_I4_1); // WaitForPresentSyncPoint.EndFrame
            il.Emit(OpCodes.Call, setPresentSync);
        }
        il.Append(lblFinalRet);
        WidenShortBranches(apply.Body);
        rtType.Methods.Add(apply);

        // ReleaseVisualMeshCpuCopies(): after EnvironmentMeshControl.moveColliders() combines World MeshColliders,
        // release duplicate CPU vertex/index arrays on visual MeshFilters not used by MeshColliders or runtime scripts.
        using var physAsm = ReadAssembly(Path.Combine(managedDir, "UnityEngine.PhysicsModule.dll"), managedDir);
        var typeDef = mscorlibAsm.MainModule.GetType("System.Type");
        var getTypeFromHandleRef = mod.ImportReference(typeDef.Methods.First(m => m.Name == "GetTypeFromHandle" && m.Parameters.Count == 1));
        var gcCollectRef = mod.ImportReference(mscorlibAsm.MainModule.GetType("System.GC").Methods.First(m => m.Name == "Collect" && m.Parameters.Count == 0));

        var objDef = coreAsm.MainModule.GetType("UnityEngine.Object");
        var objRef = mod.ImportReference(objDef);
        var findObjsRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "FindObjectsOfType" && m.Parameters.Count == 1));
        var objEqRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));
        var objNeqRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "op_Inequality" && m.Parameters.Count == 2));

        var resDef = coreAsm.MainModule.GetType("UnityEngine.Resources");
        var findAllRef = mod.ImportReference(resDef.Methods.First(m => m.Name == "FindObjectsOfTypeAll" && m.Parameters.Count == 1));
        var unloadUnusedRef = mod.ImportReference(resDef.Methods.First(m => m.Name == "UnloadUnusedAssets" && m.Parameters.Count == 0));

        var mfDef = coreAsm.MainModule.GetType("UnityEngine.MeshFilter");
        var mfRef = mod.ImportReference(mfDef);
        var mfGetSharedMeshRef = mod.ImportReference(mfDef.Methods.First(m => m.Name == "get_sharedMesh" && m.Parameters.Count == 0));

        var meshDef = coreAsm.MainModule.GetType("UnityEngine.Mesh");
        var meshRef = mod.ImportReference(meshDef);
        var meshIsReadableRef = mod.ImportReference(meshDef.Methods.First(m => m.Name == "get_isReadable" && m.Parameters.Count == 0));
        var meshUploadRef = mod.ImportReference(meshDef.Methods.First(m => m.Name == "UploadMeshData" && m.Parameters.Count == 1));

        var compDef = coreAsm.MainModule.GetType("UnityEngine.Component");
        var getCompStrRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "GetComponent" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var getCompTypeRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "GetComponent" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type"));

        var mcDef = physAsm.MainModule.GetType("UnityEngine.MeshCollider");
        var mcRef = mod.ImportReference(mcDef);
        var mcGetSharedMeshRef = mod.ImportReference(mcDef.Methods.First(m => m.Name == "get_sharedMesh" && m.Parameters.Count == 0));

        var release = new MethodDefinition(
            "ReleaseVisualMeshCpuCopies",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        release.Body.InitLocals = true;
        var vMfs = new VariableDefinition(new ArrayType(objRef));
        var vMcs = new VariableDefinition(new ArrayType(objRef));
        var vI = new VariableDefinition(mod.TypeSystem.Int32);
        var vMf = new VariableDefinition(mfRef);
        var vM = new VariableDefinition(meshRef);
        var vJ = new VariableDefinition(mod.TypeSystem.Int32);
        var vMc = new VariableDefinition(mcRef);
        var vInUse = new VariableDefinition(mod.TypeSystem.Boolean);
        release.Body.Variables.Add(vMfs);   // 0
        release.Body.Variables.Add(vMcs);   // 1
        release.Body.Variables.Add(vI);     // 2
        release.Body.Variables.Add(vMf);    // 3
        release.Body.Variables.Add(vM);     // 4
        release.Body.Variables.Add(vJ);     // 5
        release.Body.Variables.Add(vMc);    // 6
        release.Body.Variables.Add(vInUse); // 7

        var ril = release.Body.GetILProcessor();
        var rDone = ril.Create(OpCodes.Ret);
        var rLoopCond = ril.Create(OpCodes.Ldloc, vI);
        var rNextI = ril.Create(OpCodes.Ldloc, vI);
        var rInnerCond = ril.Create(OpCodes.Ldloc, vJ);
        var rNextJ = ril.Create(OpCodes.Ldloc, vJ);
        var rCheckUpload = ril.Create(OpCodes.Ldloc, vInUse);

        // mfs = Object.FindObjectsOfType(typeof(MeshFilter))
        ril.Emit(OpCodes.Ldtoken, mfRef);
        ril.Emit(OpCodes.Call, getTypeFromHandleRef);
        ril.Emit(OpCodes.Call, findObjsRef);
        ril.Emit(OpCodes.Stloc, vMfs);
        ril.Emit(OpCodes.Ldloc, vMfs);
        ril.Emit(OpCodes.Brfalse, rDone);

        // mcs = Resources.FindObjectsOfTypeAll(typeof(MeshCollider))
        ril.Emit(OpCodes.Ldtoken, mcRef);
        ril.Emit(OpCodes.Call, getTypeFromHandleRef);
        ril.Emit(OpCodes.Call, findAllRef);
        ril.Emit(OpCodes.Stloc, vMcs);

        // i = 0; goto rLoopCond
        ril.Emit(OpCodes.Ldc_I4_0);
        ril.Emit(OpCodes.Stloc, vI);
        ril.Emit(OpCodes.Br, rLoopCond);

        // loop body
        var rLoopBody = ril.Create(OpCodes.Ldloc, vMfs);
        ril.Append(rLoopBody);
        ril.Emit(OpCodes.Ldloc, vI);
        ril.Emit(OpCodes.Ldelem_Ref);
        ril.Emit(OpCodes.Isinst, mfRef);
        ril.Emit(OpCodes.Stloc, vMf);

        // if (mf == null) continue
        ril.Emit(OpCodes.Ldloc, vMf);
        ril.Emit(OpCodes.Ldnull);
        ril.Emit(OpCodes.Call, objEqRef);
        ril.Emit(OpCodes.Brtrue, rNextI);

        // m = mf.sharedMesh; if (m == null || !m.isReadable) continue
        ril.Emit(OpCodes.Ldloc, vMf);
        ril.Emit(OpCodes.Callvirt, mfGetSharedMeshRef);
        ril.Emit(OpCodes.Stloc, vM);
        ril.Emit(OpCodes.Ldloc, vM);
        ril.Emit(OpCodes.Ldnull);
        ril.Emit(OpCodes.Call, objEqRef);
        ril.Emit(OpCodes.Brtrue, rNextI);
        ril.Emit(OpCodes.Ldloc, vM);
        ril.Emit(OpCodes.Callvirt, meshIsReadableRef);
        ril.Emit(OpCodes.Brfalse, rNextI);

        // Skip MeshFilters sitting on scripts that inspect mesh vertices/normals/UVs
        foreach (string compName in new[] { "PlanarRealtimeReflection", "NineSlice", "NPCSpeechBubble", "AkSurfaceReflector", "MeshCombiner" })
        {
            ril.Emit(OpCodes.Ldloc, vMf);
            ril.Emit(OpCodes.Ldstr, compName);
            ril.Emit(OpCodes.Callvirt, getCompStrRef);
            ril.Emit(OpCodes.Ldnull);
            ril.Emit(OpCodes.Call, objNeqRef);
            ril.Emit(OpCodes.Brtrue, rNextI);
        }

        // inUse = false; if (mcs != null) scan mcs
        ril.Emit(OpCodes.Ldc_I4_0);
        ril.Emit(OpCodes.Stloc, vInUse);
        ril.Emit(OpCodes.Ldloc, vMcs);
        ril.Emit(OpCodes.Brfalse, rCheckUpload);
        ril.Emit(OpCodes.Ldc_I4_0);
        ril.Emit(OpCodes.Stloc, vJ);
        ril.Emit(OpCodes.Br, rInnerCond);

        var rInnerBody = ril.Create(OpCodes.Ldloc, vMcs);
        ril.Append(rInnerBody);
        ril.Emit(OpCodes.Ldloc, vJ);
        ril.Emit(OpCodes.Ldelem_Ref);
        ril.Emit(OpCodes.Isinst, mcRef);
        ril.Emit(OpCodes.Stloc, vMc);
        ril.Emit(OpCodes.Ldloc, vMc);
        ril.Emit(OpCodes.Ldnull);
        ril.Emit(OpCodes.Call, objEqRef);
        ril.Emit(OpCodes.Brtrue, rNextJ);
        ril.Emit(OpCodes.Ldloc, vMc);
        ril.Emit(OpCodes.Callvirt, mcGetSharedMeshRef);
        ril.Emit(OpCodes.Ldloc, vM);
        ril.Emit(OpCodes.Call, objEqRef);
        ril.Emit(OpCodes.Brfalse, rNextJ);
        ril.Emit(OpCodes.Ldc_I4_1);
        ril.Emit(OpCodes.Stloc, vInUse);
        ril.Emit(OpCodes.Br, rCheckUpload);

        ril.Append(rNextJ);
        ril.Emit(OpCodes.Ldc_I4_1);
        ril.Emit(OpCodes.Add);
        ril.Emit(OpCodes.Stloc, vJ);
        ril.Append(rInnerCond);
        ril.Emit(OpCodes.Ldloc, vMcs);
        ril.Emit(OpCodes.Ldlen);
        ril.Emit(OpCodes.Conv_I4);
        ril.Emit(OpCodes.Blt, rInnerBody);

        ril.Append(rCheckUpload);
        ril.Emit(OpCodes.Brtrue, rNextI);
        ril.Emit(OpCodes.Ldloc, vM);
        ril.Emit(OpCodes.Ldc_I4_1);
        ril.Emit(OpCodes.Callvirt, meshUploadRef);

        ril.Append(rNextI);
        ril.Emit(OpCodes.Ldc_I4_1);
        ril.Emit(OpCodes.Add);
        ril.Emit(OpCodes.Stloc, vI);
        ril.Append(rLoopCond);
        ril.Emit(OpCodes.Ldloc, vMfs);
        ril.Emit(OpCodes.Ldlen);
        ril.Emit(OpCodes.Conv_I4);
        ril.Emit(OpCodes.Blt, rLoopBody);
        ril.Append(rDone);
        WidenShortBranches(release.Body);
        rtType.Methods.Add(release);

        // UnloadUnusedCjkAtlases(): _PLAYER and _GAMEMANAGER both contain duplicate 18.2 MB CJK SDF atlases;
        // unload them at scene settle so unused languages don't occupy VRAM (Unity reloads any active one on demand).
        var strContainsRef = mod.ImportReference(strDef.Methods.First(m => m.Name == "Contains" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var strStartsWithRef = mod.ImportReference(strDef.Methods.First(m =>
            m.Name == "StartsWith" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var tex2dRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Texture2D"));
        var objGetNameRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "get_name" && m.Parameters.Count == 0));
        var unloadAssetRef = mod.ImportReference(resDef.Methods.First(m => m.Name == "UnloadAsset" && m.Parameters.Count == 1));

        var unloadCjk = new MethodDefinition(
            "UnloadUnusedCjkAtlases",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        unloadCjk.Body.InitLocals = true;
        var cArr = new VariableDefinition(new ArrayType(objRef));
        var cI = new VariableDefinition(mod.TypeSystem.Int32);
        var cObj = new VariableDefinition(objRef);
        var cName = new VariableDefinition(mod.TypeSystem.String);
        unloadCjk.Body.Variables.Add(cArr);
        unloadCjk.Body.Variables.Add(cI);
        unloadCjk.Body.Variables.Add(cObj);
        unloadCjk.Body.Variables.Add(cName);

        var cil = unloadCjk.Body.GetILProcessor();
        var cDone = cil.Create(OpCodes.Ret);
        var cCond = cil.Create(OpCodes.Ldloc, cI);
        var cNext = cil.Create(OpCodes.Ldloc, cI);
        var cDoUnload = cil.Create(OpCodes.Ldloc, cObj);

        cil.Emit(OpCodes.Ldtoken, tex2dRef);
        cil.Emit(OpCodes.Call, getTypeFromHandleRef);
        cil.Emit(OpCodes.Call, findAllRef);
        cil.Emit(OpCodes.Stloc, cArr);
        cil.Emit(OpCodes.Ldloc, cArr);
        cil.Emit(OpCodes.Brfalse, cDone);
        cil.Emit(OpCodes.Ldc_I4_0);
        cil.Emit(OpCodes.Stloc, cI);
        cil.Emit(OpCodes.Br, cCond);

        var cBody = cil.Create(OpCodes.Ldloc, cArr);
        cil.Append(cBody);
        cil.Emit(OpCodes.Ldloc, cI);
        cil.Emit(OpCodes.Ldelem_Ref);
        cil.Emit(OpCodes.Stloc, cObj);
        cil.Emit(OpCodes.Ldloc, cObj);
        cil.Emit(OpCodes.Ldnull);
        cil.Emit(OpCodes.Call, objEqRef);
        cil.Emit(OpCodes.Brtrue, cNext);
        cil.Emit(OpCodes.Ldloc, cObj);
        cil.Emit(OpCodes.Callvirt, objGetNameRef);
        cil.Emit(OpCodes.Stloc, cName);
        cil.Emit(OpCodes.Ldloc, cName);
        cil.Emit(OpCodes.Brfalse, cNext);

        foreach (string kw in new[] { "Chinese", "Japanese", "Korean", "NotoSansKR" })
        {
            cil.Emit(OpCodes.Ldloc, cName);
            cil.Emit(OpCodes.Ldstr, kw);
            cil.Emit(OpCodes.Callvirt, strContainsRef);
            cil.Emit(OpCodes.Brtrue, cDoUnload);
        }
        cil.Emit(OpCodes.Br, cNext);

        cil.Append(cDoUnload);
        cil.Emit(OpCodes.Call, unloadAssetRef);

        cil.Append(cNext);
        cil.Emit(OpCodes.Ldc_I4_1);
        cil.Emit(OpCodes.Add);
        cil.Emit(OpCodes.Stloc, cI);
        cil.Append(cCond);
        cil.Emit(OpCodes.Ldloc, cArr);
        cil.Emit(OpCodes.Ldlen);
        cil.Emit(OpCodes.Conv_I4);
        cil.Emit(OpCodes.Blt, cBody);
        cil.Append(cDone);
        WidenShortBranches(unloadCjk.Body);
        rtType.Methods.Add(unloadCjk);

        // OptimizeSceneCamerasAndNpcs(): enforce Forward + no MSAA on active cameras; set Directional=ForcePixel & Point/Spot=ForceVertex on low tier; cull offscreen NPC animators & SMRs
        using var animAsm = ReadAssembly(Path.Combine(managedDir, "UnityEngine.AnimationModule.dll"), managedDir);
        using var dirAsm = ReadAssembly(Path.Combine(managedDir, "UnityEngine.DirectorModule.dll"), managedDir);
        var camDef = coreAsm.MainModule.GetType("UnityEngine.Camera");
        var camRef = mod.ImportReference(camDef);
        var getAllCamsRef = mod.ImportReference(camDef.Methods.First(m => m.Name == "get_allCameras" && m.Parameters.Count == 0));
        var setRenderPathRef = mod.ImportReference(camDef.Methods.First(m => m.Name == "set_renderingPath" && m.Parameters.Count == 1));
        var setCamMsaaRef = mod.ImportReference(camDef.Methods.First(m => m.Name == "set_allowMSAA" && m.Parameters.Count == 1));
        var setCamEventMaskRef = mod.ImportReference(camDef.Methods.First(m => m.Name == "set_eventMask" && m.Parameters.Count == 1));
        var lightDef = coreAsm.MainModule.GetType("UnityEngine.Light");
        var lightRef = mod.ImportReference(lightDef);
        var lightGetTypeRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "get_type" && m.Parameters.Count == 0));
        var lightSetTypeRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "set_type" && m.Parameters.Count == 1));
        var lightGetSpotAngleRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "get_spotAngle" && m.Parameters.Count == 0));
        var lightGetRangeRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "get_range" && m.Parameters.Count == 0));
        var lightSetRenderModeRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "set_renderMode" && m.Parameters.Count == 1));
        var lightGetCookieRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "get_cookie" && m.Parameters.Count == 0));
        var lightSetCookieRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "set_cookie" && m.Parameters.Count == 1));
        var lightGetIntRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "get_intensity" && m.Parameters.Count == 0));
        var lightSetIntRef = mod.ImportReference(lightDef.Methods.First(m => m.Name == "set_intensity" && m.Parameters.Count == 1));
        var smrDef = coreAsm.MainModule.GetType("UnityEngine.SkinnedMeshRenderer");
        var smrRef = mod.ImportReference(smrDef);
        var setSmrOffscreenRef = mod.ImportReference(smrDef.Methods.First(m => m.Name == "set_updateWhenOffscreen" && m.Parameters.Count == 1));
        var animDef = animAsm.MainModule.GetType("UnityEngine.Animator");
        var setAnimCullRef = mod.ImportReference(animDef.Methods.First(m => m.Name == "set_cullingMode" && m.Parameters.Count == 1));
        var getAnimCtrlRef = mod.ImportReference(animDef.Methods.First(m => m.Name == "get_runtimeAnimatorController" && m.Parameters.Count == 0));
        var getCompsInChildRef = mod.ImportReference(compDef.Methods.First(m =>
            m.Name == "GetComponentsInChildren" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type"));
        var npcAnimDef = mod.GetType("NPCAnimator");
        var npcAnimField = npcAnimDef?.Fields.FirstOrDefault(f => f.Name == "anim");

        var optScene = new MethodDefinition(
            "OptimizeSceneCamerasAndNpcs",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        optScene.Body.InitLocals = true;
        var oCams = new VariableDefinition(new ArrayType(camRef));
        var oI = new VariableDefinition(mod.TypeSystem.Int32);
        var oCam = new VariableDefinition(camRef);
        var oNpcs = new VariableDefinition(new ArrayType(objRef));
        var oNpc = new VariableDefinition(npcAnimDef ?? objRef);
        var oSmrs = new VariableDefinition(new ArrayType(mod.ImportReference(compDef)));
        var oJ = new VariableDefinition(mod.TypeSystem.Int32);
        var oSmr = new VariableDefinition(smrRef);
        var oAnim = new VariableDefinition(mod.ImportReference(animDef));
        var oLights = new VariableDefinition(new ArrayType(objRef));
        var oLight = new VariableDefinition(lightRef);
        var oForceVert = new VariableDefinition(mod.TypeSystem.Boolean);
        optScene.Body.Variables.Add(oCams);
        optScene.Body.Variables.Add(oI);
        optScene.Body.Variables.Add(oCam);
        optScene.Body.Variables.Add(oNpcs);
        optScene.Body.Variables.Add(oNpc);
        optScene.Body.Variables.Add(oSmrs);
        optScene.Body.Variables.Add(oJ);
        optScene.Body.Variables.Add(oSmr);
        optScene.Body.Variables.Add(oAnim);
        optScene.Body.Variables.Add(oLights);
        optScene.Body.Variables.Add(oLight);
        optScene.Body.Variables.Add(oForceVert);

        var oil = optScene.Body.GetILProcessor();
        // Clear any stale Redeemer focus references from a prior scene load.
        // Call is patched right below once ClearRedeemerFocusState is constructed.
        var oClearPlaceholder = oil.Create(OpCodes.Nop);
        oil.Append(oClearPlaceholder);
        var oAfterCams = oil.Create(OpCodes.Nop);
        var oCamCond = oil.Create(OpCodes.Ldloc, oI);
        var oCamNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Call, getAllCamsRef);
        oil.Emit(OpCodes.Stloc, oCams);
        oil.Emit(OpCodes.Ldloc, oCams);
        oil.Emit(OpCodes.Brfalse, oAfterCams);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oCamCond);
        var oCamBody = oil.Create(OpCodes.Ldloc, oCams);
        oil.Append(oCamBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Stloc, oCam);
        oil.Emit(OpCodes.Ldloc, oCam);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oCamNext);
        oil.Emit(OpCodes.Ldloc, oCam);
        oil.Emit(OpCodes.Ldc_I4_1); // RenderingPath.Forward
        oil.Emit(OpCodes.Callvirt, setRenderPathRef);
        oil.Emit(OpCodes.Ldloc, oCam);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, setCamMsaaRef);
        oil.Emit(OpCodes.Ldloc, oCam);
        oil.Emit(OpCodes.Ldc_I4_0); // Disable desktop OnMouse* raycasts (kills SendMouseEvents:DoSendMouseEvents)
        oil.Emit(OpCodes.Callvirt, setCamEventMaskRef);
        oil.Append(oCamNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oCamCond);
        oil.Emit(OpCodes.Ldloc, oCams);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oCamBody);
        oil.Append(oAfterCams);

        // forceVert = (DD_TIER == "low") && (DD_PIXEL_LIGHTS != "1")
        var oForceVertFalse = oil.Create(OpCodes.Ldc_I4_0);
        var oForceVertSet = oil.Create(OpCodes.Stloc, oForceVert);
        oil.Emit(OpCodes.Ldstr, "DD_TIER");
        oil.Emit(OpCodes.Call, getEnvRef);
        oil.Emit(OpCodes.Ldstr, "low");
        oil.Emit(OpCodes.Call, strEqRef);
        oil.Emit(OpCodes.Brfalse, oForceVertFalse);
        oil.Emit(OpCodes.Ldstr, "DD_PIXEL_LIGHTS");
        oil.Emit(OpCodes.Call, getEnvRef);
        oil.Emit(OpCodes.Ldstr, "1");
        oil.Emit(OpCodes.Call, strEqRef);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Ceq);
        oil.Emit(OpCodes.Br, oForceVertSet);
        oil.Append(oForceVertFalse);
        oil.Append(oForceVertSet);

        var getGoRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "get_gameObject" && m.Parameters.Count == 0));
        var goDef = coreAsm.MainModule.GetType("UnityEngine.GameObject");
        var goCompareTagRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "CompareTag" && m.Parameters.Count == 1));
        var goGetSceneRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "get_scene" && m.Parameters.Count == 0));
        var sceneDef = coreAsm.MainModule.GetType("UnityEngine.SceneManagement.Scene");
        var sceneRef = mod.ImportReference(sceneDef);
        var sceneIsValidRef = mod.ImportReference(sceneDef.Methods.First(m => m.Name == "IsValid" && m.Parameters.Count == 0));
        var smrSetQualityRef = mod.ImportReference(smrDef.Methods.First(m => m.Name == "set_quality" && m.Parameters.Count == 1));
        var oScene = new VariableDefinition(sceneRef);
        optScene.Body.Variables.Add(oScene);

        var oAfterLights = oil.Create(OpCodes.Nop);
        var oLightCond = oil.Create(OpCodes.Ldloc, oI);
        var oLightNext = oil.Create(OpCodes.Ldloc, oI);
        var oLightNonDir = oil.Create(OpCodes.Ldloc, oForceVert);
        oil.Emit(OpCodes.Ldtoken, lightRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oLights);
        oil.Emit(OpCodes.Ldloc, oLights);
        oil.Emit(OpCodes.Brfalse, oAfterLights);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oLightCond);
        var oLightBody = oil.Create(OpCodes.Ldloc, oLights);
        oil.Append(oLightBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, lightRef);
        oil.Emit(OpCodes.Stloc, oLight);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oLightNext);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Brfalse, oLightNext);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetTypeRef);
        oil.Emit(OpCodes.Ldc_I4_1); // LightType.Directional
        oil.Emit(OpCodes.Bne_Un, oLightNonDir);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldc_I4_1); // LightRenderMode.ForcePixel
        oil.Emit(OpCodes.Callvirt, lightSetRenderModeRef);
        // Strip Directional light cookies on DD_TIER=low (unless DD_COOKIES=1) to eliminate the
        // full-scene ForwardAdd (DIRECTIONAL_COOKIE) pass; scale intensity by 0.70 to preserve exposure.
        oil.Emit(OpCodes.Call, stripCookies);
        oil.Emit(OpCodes.Brfalse, oLightNext);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetCookieRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brfalse, oLightNext);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Callvirt, lightSetCookieRef);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetIntRef);
        oil.Emit(OpCodes.Ldc_R4, 0.70f);
        oil.Emit(OpCodes.Mul);
        oil.Emit(OpCodes.Callvirt, lightSetIntRef);
        oil.Emit(OpCodes.Br, oLightNext);
        oil.Append(oLightNonDir);
        oil.Emit(OpCodes.Brfalse, oLightNext);
        // Convert Betty's wide key spotlights (_LightSource*, Spot, spotAngle > 50, range >= 140)
        // in level12 R_Betty & level27 to Directional (intensity *= 0.25, cookie = null, ForcePixel) so
        // they shade coatBase per-pixel inside ForwardBase with zero 2x ForwardAdd (SPOT) pass!
        // Idempotent: subsequent runs see type == Directional and skip this branch.
        var oLightAsDir = oil.Create(OpCodes.Ldloc, oLight);
        var oLightAsVert = oil.Create(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, objGetNameRef);
        oil.Emit(OpCodes.Ldstr, "_LightSource");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oLightAsVert);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetTypeRef);
        oil.Emit(OpCodes.Ldc_I4_0); // LightType.Spot
        oil.Emit(OpCodes.Bne_Un, oLightAsVert);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetSpotAngleRef);
        oil.Emit(OpCodes.Ldc_R4, 50f);
        oil.Emit(OpCodes.Ble_Un, oLightAsVert);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetRangeRef);
        oil.Emit(OpCodes.Ldc_R4, 140f);
        oil.Emit(OpCodes.Blt_Un, oLightAsVert);
        oil.Append(oLightAsDir);
        oil.Emit(OpCodes.Ldc_I4_1); // LightType.Directional
        oil.Emit(OpCodes.Callvirt, lightSetTypeRef);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Callvirt, lightGetIntRef);
        oil.Emit(OpCodes.Ldc_R4, 0.25f);
        oil.Emit(OpCodes.Mul);
        oil.Emit(OpCodes.Callvirt, lightSetIntRef);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Callvirt, lightSetCookieRef);
        oil.Emit(OpCodes.Ldloc, oLight);
        oil.Emit(OpCodes.Ldc_I4_1); // LightRenderMode.ForcePixel
        oil.Emit(OpCodes.Callvirt, lightSetRenderModeRef);
        oil.Emit(OpCodes.Br, oLightNext);
        oil.Append(oLightAsVert);
        oil.Emit(OpCodes.Ldc_I4_2); // LightRenderMode.ForceVertex
        oil.Emit(OpCodes.Callvirt, lightSetRenderModeRef);
        oil.Append(oLightNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oLightCond);
        oil.Emit(OpCodes.Ldloc, oLights);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oLightBody);
        oil.Append(oAfterLights);

        // 2) Global SkinnedMeshRenderer + Animator culling + disable unused GraphicRaycasters
        var getCompInChildSingleRef = mod.ImportReference(compDef.Methods.First(m =>
            m.Name == "GetComponentInChildren" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type"));
        var behSetEnabledRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Behaviour")
            .Methods.First(m => m.Name == "set_enabled" && m.Parameters.Count == 1));
        var behRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Behaviour"));

        var uiPath = Path.Combine(managedDir, "UnityEngine.UI.dll");
        TypeReference raycasterRef = null;
        if (File.Exists(uiPath))
        {
            using var uiAsm = ReadAssembly(uiPath, managedDir);
            var grDef = uiAsm.MainModule.GetType("UnityEngine.UI.GraphicRaycaster");
            if (grDef != null) raycasterRef = mod.ImportReference(grDef);
        }

        var oObjArr = new VariableDefinition(new ArrayType(objRef));
        var oBeh = new VariableDefinition(behRef);
        optScene.Body.Variables.Add(oObjArr);
        optScene.Body.Variables.Add(oBeh);

        if (raycasterRef != null)
        {
            var oAfterRay = oil.Create(OpCodes.Nop);
            var oRayCond = oil.Create(OpCodes.Ldloc, oI);
            var oRayNext = oil.Create(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldtoken, raycasterRef);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Call, findObjsRef);
            oil.Emit(OpCodes.Stloc, oObjArr);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Brfalse, oAfterRay);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Emit(OpCodes.Br, oRayCond);
            var oRayBody = oil.Create(OpCodes.Ldloc, oObjArr);
            oil.Append(oRayBody);
            oil.Emit(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldelem_Ref);
            oil.Emit(OpCodes.Isinst, behRef);
            oil.Emit(OpCodes.Stloc, oBeh);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oRayNext);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Callvirt, behSetEnabledRef);
            oil.Append(oRayNext);
            oil.Emit(OpCodes.Ldc_I4_1);
            oil.Emit(OpCodes.Add);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Append(oRayCond);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Ldlen);
            oil.Emit(OpCodes.Conv_I4);
            oil.Emit(OpCodes.Blt, oRayBody);
            oil.Append(oAfterRay);
        }

        // NormalizeSmrBounds(SkinnedMeshRenderer smr, float maxWorldSize):
        // Death's Door's Blender FBX rigs have rootBone.lossyScale = 100..254x; SkinnedMeshFixer's
        // localBounds=20 inflates world AABB to 2-5 km, breaking frustum culling & Animator.CullCompletely!
        var transDef = coreAsm.MainModule.GetType("UnityEngine.Transform");
        var transRef = mod.ImportReference(transDef);
        var transGetLossyScaleRef = mod.ImportReference(transDef.Methods.First(m => m.Name == "get_lossyScale" && m.Parameters.Count == 0));
        var smrGetRootBoneRef = mod.ImportReference(smrDef.Methods.First(m => m.Name == "get_rootBone" && m.Parameters.Count == 0));
        var smrSetLocalBoundsRef = mod.ImportReference(smrDef.Methods.First(m => m.Name == "set_localBounds" && m.Parameters.Count == 1));
        var getTransformRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "get_transform" && m.Parameters.Count == 0));
        var rendDef = coreAsm.MainModule.GetType("UnityEngine.Renderer");
        var rendGetBoundsRef = mod.ImportReference(rendDef.Methods.First(m => m.Name == "get_bounds" && m.Parameters.Count == 0));
        var boundsDef = coreAsm.MainModule.GetType("UnityEngine.Bounds");
        var boundsRef = mod.ImportReference(boundsDef);
        var boundsCtorRef = mod.ImportReference(boundsDef.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 2));
        var boundsGetSizeRef = mod.ImportReference(boundsDef.Methods.First(m => m.Name == "get_size" && m.Parameters.Count == 0));
        var vec3Def = coreAsm.MainModule.GetType("UnityEngine.Vector3");
        var vec3Ref = mod.ImportReference(vec3Def);
        var vec3CtorRef = mod.ImportReference(vec3Def.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 3));
        var vec3X = mod.ImportReference(vec3Def.Fields.First(f => f.Name == "x"));
        var vec3Y = mod.ImportReference(vec3Def.Fields.First(f => f.Name == "y"));
        var vec3Z = mod.ImportReference(vec3Def.Fields.First(f => f.Name == "z"));
        var mathDef = mscorlibAsm.MainModule.GetType("System.Math");
        var mathAbsF = mod.ImportReference(mathDef.Methods.First(m => m.Name == "Abs" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Single"));
        var mathMaxF = mod.ImportReference(mathDef.Methods.First(m => m.Name == "Max" && m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "System.Single"));
        var mathMinF = mod.ImportReference(mathDef.Methods.First(m => m.Name == "Min" && m.Parameters.Count == 2 && m.Parameters[0].ParameterType.FullName == "System.Single"));

        var normSmr = new MethodDefinition(
            "NormalizeSmrBounds",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        normSmr.Parameters.Add(new ParameterDefinition("smr", ParameterAttributes.None, smrRef));
        normSmr.Parameters.Add(new ParameterDefinition("maxWorldSize", ParameterAttributes.None, mod.TypeSystem.Single));
        normSmr.Body.InitLocals = true;
        var nBone = new VariableDefinition(transRef);
        var nLs = new VariableDefinition(vec3Ref);
        var nScale = new VariableDefinition(mod.TypeSystem.Single);
        var nS = new VariableDefinition(mod.TypeSystem.Single);
        var nZero = new VariableDefinition(vec3Ref);
        var nSz = new VariableDefinition(vec3Ref);
        var nB = new VariableDefinition(boundsRef);
        normSmr.Body.Variables.Add(nBone);
        normSmr.Body.Variables.Add(nLs);
        normSmr.Body.Variables.Add(nScale);
        normSmr.Body.Variables.Add(nS);
        normSmr.Body.Variables.Add(nZero);
        normSmr.Body.Variables.Add(nSz);
        normSmr.Body.Variables.Add(nB);
        var nil = normSmr.Body.GetILProcessor();
        var nRet = nil.Create(OpCodes.Ret);
        var nHaveBone = nil.Create(OpCodes.Ldloc, nBone);
        nil.Emit(OpCodes.Ldarg_0);
        nil.Emit(OpCodes.Ldnull);
        nil.Emit(OpCodes.Call, objEqRef);
        nil.Emit(OpCodes.Brtrue, nRet);
        nil.Emit(OpCodes.Ldarg_0);
        nil.Emit(OpCodes.Callvirt, smrGetRootBoneRef);
        nil.Emit(OpCodes.Stloc, nBone);
        nil.Emit(OpCodes.Ldloc, nBone);
        nil.Emit(OpCodes.Ldnull);
        nil.Emit(OpCodes.Call, objNeqRef);
        nil.Emit(OpCodes.Brtrue, nHaveBone);
        nil.Emit(OpCodes.Ldarg_0);
        nil.Emit(OpCodes.Callvirt, getTransformRef);
        nil.Emit(OpCodes.Stloc, nBone);
        nil.Append(nHaveBone);
        nil.Emit(OpCodes.Callvirt, transGetLossyScaleRef);
        nil.Emit(OpCodes.Stloc, nLs);
        // scale = Math.Max(1f, Math.Max(Math.Abs(ls.x), Math.Max(Math.Abs(ls.y), Math.Abs(ls.z))))
        nil.Emit(OpCodes.Ldc_R4, 1f);
        nil.Emit(OpCodes.Ldloc, nLs);
        nil.Emit(OpCodes.Ldfld, vec3X);
        nil.Emit(OpCodes.Call, mathAbsF);
        nil.Emit(OpCodes.Ldloc, nLs);
        nil.Emit(OpCodes.Ldfld, vec3Y);
        nil.Emit(OpCodes.Call, mathAbsF);
        nil.Emit(OpCodes.Ldloc, nLs);
        nil.Emit(OpCodes.Ldfld, vec3Z);
        nil.Emit(OpCodes.Call, mathAbsF);
        nil.Emit(OpCodes.Call, mathMaxF);
        nil.Emit(OpCodes.Call, mathMaxF);
        nil.Emit(OpCodes.Call, mathMaxF);
        nil.Emit(OpCodes.Stloc, nScale);
        // s = Math.Min(maxWorldSize, 14f) / scale
        nil.Emit(OpCodes.Ldarg_1);
        nil.Emit(OpCodes.Ldc_R4, 14f);
        nil.Emit(OpCodes.Call, mathMinF);
        nil.Emit(OpCodes.Ldloc, nScale);
        nil.Emit(OpCodes.Div);
        nil.Emit(OpCodes.Stloc, nS);
        nil.Emit(OpCodes.Ldloca, nZero);
        nil.Emit(OpCodes.Initobj, vec3Ref);
        nil.Emit(OpCodes.Ldloca, nSz);
        nil.Emit(OpCodes.Ldloc, nS);
        nil.Emit(OpCodes.Ldloc, nS);
        nil.Emit(OpCodes.Ldloc, nS);
        nil.Emit(OpCodes.Call, vec3CtorRef);
        nil.Emit(OpCodes.Ldloca, nB);
        nil.Emit(OpCodes.Ldloc, nZero);
        nil.Emit(OpCodes.Ldloc, nSz);
        nil.Emit(OpCodes.Call, boundsCtorRef);
        nil.Emit(OpCodes.Ldarg_0);
        nil.Emit(OpCodes.Ldloc, nB);
        nil.Emit(OpCodes.Callvirt, smrSetLocalBoundsRef);
        nil.Append(nRet);
        WidenShortBranches(normSmr.Body);
        rtType.Methods.Add(normSmr);

        // Global SMR: updateWhenOffscreen = false on all non-Player SMRs + normalize oversized world bounds (> 25m)
        // + low-tier ForestSpirit sub-petal SMR cull (SmallPetals/TinyPetals/BigPetals_skirt on layer 27)
        var rendSetEnabledRef = mod.ImportReference(rendDef.Methods.First(m => m.Name == "set_enabled" && m.Parameters.Count == 1));
        var goGetLayerRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "get_layer" && m.Parameters.Count == 0));
        var goSetActiveRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "SetActive" && m.Parameters.Count == 1));
        var objGetInstanceIdRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "GetInstanceID" && m.Parameters.Count == 0));
        var mrDef = coreAsm.MainModule.GetType("UnityEngine.MeshRenderer");
        var mrRef = mod.ImportReference(mrDef);

        using var psAsm = ReadAssembly(Path.Combine(managedDir, "UnityEngine.ParticleSystemModule.dll"), managedDir);
        var psDef = psAsm.MainModule.GetType("UnityEngine.ParticleSystem");
        var psRef = mod.ImportReference(psDef);
        var psGetMainRef = mod.ImportReference(psDef.Methods.First(m => m.Name == "get_main" && m.Parameters.Count == 0));
        var psMainDef = psDef.NestedTypes.First(t => t.Name == "MainModule");
        var psMainRef = mod.ImportReference(psMainDef);
        var psMainGetMaxRef = mod.ImportReference(psMainDef.Methods.First(m => m.Name == "get_maxParticles" && m.Parameters.Count == 0));
        var psMainSetMaxRef = mod.ImportReference(psMainDef.Methods.First(m => m.Name == "set_maxParticles" && m.Parameters.Count == 1));
        var psrDef = psAsm.MainModule.GetType("UnityEngine.ParticleSystemRenderer");
        var psrRef = mod.ImportReference(psrDef);
        var psrGetRenderModeRef = mod.ImportReference(psrDef.Methods.First(m => m.Name == "get_renderMode" && m.Parameters.Count == 0));

        var oBounds = new VariableDefinition(boundsRef);
        var oSize = new VariableDefinition(vec3Ref);
        var oLowDecor = new VariableDefinition(mod.TypeSystem.Boolean);
        var oName = new VariableDefinition(mod.TypeSystem.String);
        var oMr = new VariableDefinition(mrRef);
        var oPs = new VariableDefinition(psRef);
        var oPsMain = new VariableDefinition(psMainRef);
        var oPsr = new VariableDefinition(psrRef);
        var oIsScene = new VariableDefinition(mod.TypeSystem.Boolean);
        optScene.Body.Variables.Add(oBounds);
        optScene.Body.Variables.Add(oSize);
        optScene.Body.Variables.Add(oLowDecor);
        optScene.Body.Variables.Add(oName);
        optScene.Body.Variables.Add(oMr);
        optScene.Body.Variables.Add(oPs);
        optScene.Body.Variables.Add(oPsMain);
        optScene.Body.Variables.Add(oPsr);
        optScene.Body.Variables.Add(oIsScene);

        // oLowDecor = (DD_TIER == "low") && (DD_FULL_DECOR != "1")
        var oLowDecorFalse = oil.Create(OpCodes.Ldc_I4_0);
        var oLowDecorSet = oil.Create(OpCodes.Stloc, oLowDecor);
        oil.Emit(OpCodes.Ldstr, "DD_TIER");
        oil.Emit(OpCodes.Call, getEnvRef);
        oil.Emit(OpCodes.Ldstr, "low");
        oil.Emit(OpCodes.Call, strEqRef);
        oil.Emit(OpCodes.Brfalse, oLowDecorFalse);
        oil.Emit(OpCodes.Ldstr, "DD_FULL_DECOR");
        oil.Emit(OpCodes.Call, getEnvRef);
        oil.Emit(OpCodes.Ldstr, "1");
        oil.Emit(OpCodes.Call, strEqRef);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Ceq);
        oil.Emit(OpCodes.Br, oLowDecorSet);
        oil.Append(oLowDecorFalse);
        oil.Append(oLowDecorSet);

        var oAfterAllSmr = oil.Create(OpCodes.Nop);
        var oAllSmrCond = oil.Create(OpCodes.Ldloc, oI);
        var oAllSmrNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldtoken, smrRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oObjArr);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Brfalse, oAfterAllSmr);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oAllSmrCond);
        var oAllSmrBody = oil.Create(OpCodes.Ldloc, oObjArr);
        oil.Append(oAllSmrBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, smrRef);
        oil.Emit(OpCodes.Stloc, oSmr);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oAllSmrNext);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Brfalse, oAllSmrNext);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldstr, "Player");
        oil.Emit(OpCodes.Callvirt, goCompareTagRef);
        var oSmrNonPlayer = oil.Create(OpCodes.Nop);
        oil.Emit(OpCodes.Brfalse, oSmrNonPlayer);
        // Keep Player crow at Bone2 (2) for crisp cape/wings even when global skinWeights is OneBone on low tier
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Ldc_I4_2); // SkinQuality.Bone2
        oil.Emit(OpCodes.Callvirt, smrSetQualityRef);
        oil.Emit(OpCodes.Br, oAllSmrNext);
        oil.Append(oSmrNonPlayer);
        // Ensure all non-Player SMRs honor QualitySettings.skinWeights (SkinQuality.Auto = 0)
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Ldc_I4_0); // SkinQuality.Auto
        oil.Emit(OpCodes.Callvirt, smrSetQualityRef);
        // On low tier, hide secondary petal SMRs on ForestSpirits (layer 27)
        var oSmrKeep = oil.Create(OpCodes.Ldloc, oSmr);
        var oSmrDisable = oil.Create(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Ldloc, oLowDecor);
        oil.Emit(OpCodes.Brfalse, oSmrKeep);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetLayerRef);
        oil.Emit(OpCodes.Ldc_I4, 27); // Layer 27 = ForestSpirits
        oil.Emit(OpCodes.Bne_Un, oSmrKeep);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Callvirt, objGetNameRef);
        oil.Emit(OpCodes.Stloc, oName);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Brfalse, oSmrKeep);
        foreach (string petalName in new[] { "SmallPetals", "TinyPetals", "BigPetals_skirt" })
        {
            oil.Emit(OpCodes.Ldloc, oName);
            oil.Emit(OpCodes.Ldstr, petalName);
            oil.Emit(OpCodes.Call, strEqRef);
            oil.Emit(OpCodes.Brtrue, oSmrDisable);
        }
        oil.Emit(OpCodes.Br, oSmrKeep);
        oil.Append(oSmrDisable);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, rendSetEnabledRef);
        oil.Emit(OpCodes.Br, oAllSmrNext);
        oil.Append(oSmrKeep);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, setSmrOffscreenRef);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Callvirt, rendGetBoundsRef);
        oil.Emit(OpCodes.Stloc, oBounds);
        oil.Emit(OpCodes.Ldloca, oBounds);
        oil.Emit(OpCodes.Call, boundsGetSizeRef);
        oil.Emit(OpCodes.Stloc, oSize);
        oil.Emit(OpCodes.Ldloc, oSize);
        oil.Emit(OpCodes.Ldfld, vec3X);
        oil.Emit(OpCodes.Ldc_R4, 25f);
        oil.Emit(OpCodes.Ble_Un, oAllSmrNext);
        oil.Emit(OpCodes.Ldloc, oSmr);
        oil.Emit(OpCodes.Ldc_R4, 14f);
        oil.Emit(OpCodes.Call, normSmr);
        oil.Append(oAllSmrNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oAllSmrCond);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oAllSmrBody);
        oil.Append(oAfterAllSmr);

        // Low-tier tiny decorative MeshRenderer & boss ParticleSystem trim (skip when DD_FULL_DECOR=1)
        var oAfterLowDecor = oil.Create(OpCodes.Nop);
        oil.Emit(OpCodes.Ldloc, oLowDecor);
        oil.Emit(OpCodes.Brfalse, oAfterLowDecor);

        // Pass A: MeshRenderer tiny decor cull (includes inactive rooms/bosses via FindObjectsOfTypeAll + scene.IsValid())
        var oAfterMr = oil.Create(OpCodes.Nop);
        var oMrCond = oil.Create(OpCodes.Ldloc, oI);
        var oMrNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldtoken, mrRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oObjArr);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Brfalse, oAfterMr);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oMrCond);

        var oMrBody = oil.Create(OpCodes.Ldloc, oObjArr);
        var oMrDisableRend = oil.Create(OpCodes.Ldloc, oMr);
        var oMrCheckMush = oil.Create(OpCodes.Ldloc, oName);
        var oMrCheckMushDo = oil.Create(OpCodes.Ldloc, oMr);
        var oMrCheckLeaf = oil.Create(OpCodes.Ldloc, oName);
        var oMrCheckLeafDo = oil.Create(OpCodes.Ldloc, oMr);
        var oMrCheckBush = oil.Create(OpCodes.Ldloc, oName);

        oil.Append(oMrBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, mrRef);
        oil.Emit(OpCodes.Stloc, oMr);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oMrNext);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Brfalse, oMrNext);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Callvirt, objGetNameRef);
        oil.Emit(OpCodes.Stloc, oName);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Brfalse, oMrNext);

        // 100% cull: smallRock*, treeRopeAround*
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "smallRock");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oMrDisableRend);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "treeRopeAround");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oMrDisableRend);

        // 100% cull (whole GO so child mushroomTop hides too, never MushroomMedium or collider-bearing red magic mushrooms): Mushroom1*, Mushroom2*
        oil.Append(oMrCheckMush);
        oil.Emit(OpCodes.Ldstr, "Mushroom1");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oMrCheckMushDo);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "Mushroom2");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oMrCheckLeaf);
        oil.Append(oMrCheckMushDo);
        oil.Emit(OpCodes.Ldstr, "Collider");
        oil.Emit(OpCodes.Callvirt, getCompStrRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brtrue, oMrNext);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, goSetActiveRef);
        oil.Emit(OpCodes.Br, oMrNext);

        // 75% cull: floorPlantLeaf*, plantPotLeaf*
        oil.Append(oMrCheckLeaf);
        oil.Emit(OpCodes.Ldstr, "floorPlantLeaf");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oMrCheckLeafDo);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "plantPotLeaf");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oMrCheckBush);
        oil.Append(oMrCheckLeafDo);
        oil.Emit(OpCodes.Call, objGetInstanceIdRef);
        oil.Emit(OpCodes.Ldc_I4_3);
        oil.Emit(OpCodes.And);
        oil.Emit(OpCodes.Brfalse, oMrNext);
        oil.Emit(OpCodes.Br, oMrDisableRend);

        // 50% cull: collider-less leafPile* (BushStatic is now offline-batched into static chunks)
        oil.Append(oMrCheckBush);
        oil.Emit(OpCodes.Ldstr, "leafPile");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oMrNext);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Call, objGetInstanceIdRef);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.And);
        oil.Emit(OpCodes.Brfalse, oMrNext);
        oil.Emit(OpCodes.Ldloc, oMr);
        oil.Emit(OpCodes.Ldstr, "Collider");
        oil.Emit(OpCodes.Callvirt, getCompStrRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brtrue, oMrNext);

        oil.Append(oMrDisableRend);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, rendSetEnabledRef);

        oil.Append(oMrNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oMrCond);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oMrBody);
        oil.Append(oAfterMr);

        // Pass B: ParticleSystem budget (scene + runtime prefab assets!).
        // Keep scene.IsValid() guard around CompareTag("Player") and VineParticles SetActive(false) so prefab
        // assets in sharedassets*.assets are never disabled, while capping their 3D-mesh maxParticles <= 6
        // (kills 626-1,504 KB Cloud mesh vertex buffer spikes in lod2_garden, lod2_forest, redeemer).
        var oAfterPs = oil.Create(OpCodes.Nop);
        var oPsCond = oil.Create(OpCodes.Ldloc, oI);
        var oPsNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldtoken, psRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oObjArr);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Brfalse, oAfterPs);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oPsCond);

        var oPsBody = oil.Create(OpCodes.Ldloc, oObjArr);
        var oPsNotPlayer = oil.Create(OpCodes.Ldloc, oPs);
        var oPsCapMax = oil.Create(OpCodes.Ldloc, oIsScene);
        var oPsCap3 = oil.Create(OpCodes.Ldloc, oPs);
        var oPsCheckSlam = oil.Create(OpCodes.Ldloc, oName);
        var oPsCheckMesh = oil.Create(OpCodes.Ldloc, oPs);
        var oPsCap6 = oil.Create(OpCodes.Ldloc, oPs);
        var oPsCap12 = oil.Create(OpCodes.Ldloc, oPs);
        var oPsCap8 = oil.Create(OpCodes.Ldloc, oPs);
        oil.Append(oPsBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, psRef);
        oil.Emit(OpCodes.Stloc, oPs);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oPsNext);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Stloc, oIsScene);
        oil.Emit(OpCodes.Ldloc, oIsScene);
        oil.Emit(OpCodes.Brfalse, oPsNotPlayer);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldstr, "Player");
        oil.Emit(OpCodes.Callvirt, goCompareTagRef);
        oil.Emit(OpCodes.Brtrue, oPsNext);
        oil.Append(oPsNotPlayer);
        oil.Emit(OpCodes.Callvirt, objGetNameRef);
        oil.Emit(OpCodes.Stloc, oName);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Brfalse, oPsCheckMesh);
        oil.Emit(OpCodes.Ldloc, oIsScene);
        oil.Emit(OpCodes.Brfalse, oPsCheckSlam);
        var oPsCheckSubLeaf = oil.Create(OpCodes.Ldloc, oName);
        var oPsCheckPollen = oil.Create(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "VineParticles");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oPsCheckSubLeaf);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Call, objGetInstanceIdRef);
        oil.Emit(OpCodes.Ldc_I4, 15); // Keep 1/15 VineParticles (4 active on _FORESTMOTHER_BOSS, 1 per vine)
        oil.Emit(OpCodes.Rem_Un);
        oil.Emit(OpCodes.Brfalse, oPsCap3);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, goSetActiveRef);
        oil.Emit(OpCodes.Br, oPsNext);

        // SubLeaf (R_Garden LeafPile/Particles/SubLeaf, rate=100): keep 25% capped <= 3
        oil.Append(oPsCheckSubLeaf);
        oil.Emit(OpCodes.Ldstr, "SubLeaf");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oPsCheckPollen);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Call, objGetInstanceIdRef);
        oil.Emit(OpCodes.Ldc_I4_3);
        oil.Emit(OpCodes.And);
        oil.Emit(OpCodes.Brfalse, oPsCap3);
        oil.Emit(OpCodes.Ldloc, oPs);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, goSetActiveRef);
        oil.Emit(OpCodes.Br, oPsNext);

        // AmbientPollen (ROOM_Arena_Forest): cap <= 3
        oil.Append(oPsCheckPollen);
        oil.Emit(OpCodes.Ldstr, "AmbientPollen");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oPsCap3);
        oil.Emit(OpCodes.Br, oPsCheckSlam);

        // Kept VineParticles: cap maxParticles <= 3
        oil.Append(oPsCap3);
        oil.Emit(OpCodes.Callvirt, psGetMainRef);
        oil.Emit(OpCodes.Stloc, oPsMain);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Call, psMainGetMaxRef);
        oil.Emit(OpCodes.Ldc_I4_3);
        oil.Emit(OpCodes.Ble, oPsNext);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Ldc_I4_3);
        oil.Emit(OpCodes.Call, psMainSetMaxRef);
        oil.Emit(OpCodes.Br, oPsNext);

        // SlamParticle: cap maxParticles <= 6
        oil.Append(oPsCheckSlam);
        oil.Emit(OpCodes.Ldstr, "SlamParticle");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brtrue, oPsCap6);

        // 3D-mesh ParticleSystemRenderer (renderMode == Mesh (4)): cap maxParticles <= 6 (scene & prefabs!)
        oil.Append(oPsCheckMesh);
        oil.Emit(OpCodes.Ldtoken, psrRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Callvirt, getCompTypeRef);
        oil.Emit(OpCodes.Isinst, psrRef);
        oil.Emit(OpCodes.Stloc, oPsr);
        oil.Emit(OpCodes.Ldloc, oPsr);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brfalse, oPsCapMax);
        oil.Emit(OpCodes.Ldloc, oPsr);
        oil.Emit(OpCodes.Callvirt, psrGetRenderModeRef);
        oil.Emit(OpCodes.Ldc_I4_4); // ParticleSystemRenderMode.Mesh
        oil.Emit(OpCodes.Bne_Un, oPsCapMax);

        oil.Append(oPsCap6);
        oil.Emit(OpCodes.Callvirt, psGetMainRef);
        oil.Emit(OpCodes.Stloc, oPsMain);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Call, psMainGetMaxRef);
        oil.Emit(OpCodes.Ldc_I4_6);
        oil.Emit(OpCodes.Ble, oPsNext);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Ldc_I4_6);
        oil.Emit(OpCodes.Call, psMainSetMaxRef);
        oil.Emit(OpCodes.Br, oPsNext);

        // Non-mesh ParticleSystems: cap scene <= 8, prefabs <= 12
        oil.Append(oPsCapMax);
        oil.Emit(OpCodes.Brtrue, oPsCap8);
        oil.Append(oPsCap12);
        oil.Emit(OpCodes.Callvirt, psGetMainRef);
        oil.Emit(OpCodes.Stloc, oPsMain);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Call, psMainGetMaxRef);
        oil.Emit(OpCodes.Ldc_I4, 12);
        oil.Emit(OpCodes.Ble, oPsNext);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Ldc_I4, 12);
        oil.Emit(OpCodes.Call, psMainSetMaxRef);
        oil.Emit(OpCodes.Br, oPsNext);

        oil.Append(oPsCap8);
        oil.Emit(OpCodes.Callvirt, psGetMainRef);
        oil.Emit(OpCodes.Stloc, oPsMain);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Call, psMainGetMaxRef);
        oil.Emit(OpCodes.Ldc_I4_8);
        oil.Emit(OpCodes.Ble, oPsNext);
        oil.Emit(OpCodes.Ldloca, oPsMain);
        oil.Emit(OpCodes.Ldc_I4_8);
        oil.Emit(OpCodes.Call, psMainSetMaxRef);

        oil.Append(oPsNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oPsCond);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oPsBody);
        oil.Append(oAfterPs);

        // Pass C: Disable FinalIK (AILookAtIK & LookAtIK) on all non-Player characters/bosses (incl. _FORESTMOTHER_BOSS's 139-bone rig!)
        // + thin non-interactable spectator ForestSpirits to 25% (~11 cheering wall spirits instead of 44)
        var aiLookType = mod.GetType("AILookAtIK");
        var rmLookType = mod.GetType("RootMotion.FinalIK.LookAtIK");
        foreach (var ikType in new[] { aiLookType, rmLookType }.Where(t => t != null))
        {
            var oAfterIk = oil.Create(OpCodes.Nop);
            var oIkCond = oil.Create(OpCodes.Ldloc, oI);
            var oIkNext = oil.Create(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldtoken, ikType);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Call, findAllRef);
            oil.Emit(OpCodes.Stloc, oObjArr);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Brfalse, oAfterIk);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Emit(OpCodes.Br, oIkCond);
            var oIkBody = oil.Create(OpCodes.Ldloc, oObjArr);
            oil.Append(oIkBody);
            oil.Emit(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldelem_Ref);
            oil.Emit(OpCodes.Isinst, behRef);
            oil.Emit(OpCodes.Stloc, oBeh);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oIkNext);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Callvirt, getGoRef);
            oil.Emit(OpCodes.Callvirt, goGetSceneRef);
            oil.Emit(OpCodes.Stloc, oScene);
            oil.Emit(OpCodes.Ldloca, oScene);
            oil.Emit(OpCodes.Call, sceneIsValidRef);
            oil.Emit(OpCodes.Brfalse, oIkNext);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Callvirt, getGoRef);
            oil.Emit(OpCodes.Ldstr, "Player");
            oil.Emit(OpCodes.Callvirt, goCompareTagRef);
            oil.Emit(OpCodes.Brtrue, oIkNext);
            oil.Emit(OpCodes.Ldloc, oBeh);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Callvirt, behSetEnabledRef);
            oil.Append(oIkNext);
            oil.Emit(OpCodes.Ldc_I4_1);
            oil.Emit(OpCodes.Add);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Append(oIkCond);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Ldlen);
            oil.Emit(OpCodes.Conv_I4);
            oil.Emit(OpCodes.Blt, oIkBody);
            oil.Append(oAfterIk);
        }

        var fsTypeOpt = mod.GetType("ForestSpirit");
        var fsInteractFieldOpt = fsTypeOpt?.Fields.FirstOrDefault(f => f.Name == "interactable");
        if (fsTypeOpt != null && fsInteractFieldOpt != null)
        {
            var oFs = new VariableDefinition(fsTypeOpt);
            optScene.Body.Variables.Add(oFs);
            var oAfterFs = oil.Create(OpCodes.Nop);
            var oFsCond = oil.Create(OpCodes.Ldloc, oI);
            var oFsNext = oil.Create(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldtoken, fsTypeOpt);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Call, findAllRef);
            oil.Emit(OpCodes.Stloc, oObjArr);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Brfalse, oAfterFs);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Emit(OpCodes.Br, oFsCond);
            var oFsBody = oil.Create(OpCodes.Ldloc, oObjArr);
            oil.Append(oFsBody);
            oil.Emit(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldelem_Ref);
            oil.Emit(OpCodes.Isinst, fsTypeOpt);
            oil.Emit(OpCodes.Stloc, oFs);
            oil.Emit(OpCodes.Ldloc, oFs);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oFsNext);
            oil.Emit(OpCodes.Ldloc, oFs);
            oil.Emit(OpCodes.Callvirt, getGoRef);
            oil.Emit(OpCodes.Callvirt, goGetSceneRef);
            oil.Emit(OpCodes.Stloc, oScene);
            oil.Emit(OpCodes.Ldloca, oScene);
            oil.Emit(OpCodes.Call, sceneIsValidRef);
            oil.Emit(OpCodes.Brfalse, oFsNext);
            oil.Emit(OpCodes.Ldloc, oFs);
            oil.Emit(OpCodes.Ldfld, fsInteractFieldOpt);
            oil.Emit(OpCodes.Brtrue, oFsNext); // keep 100% of interactable spirits
            oil.Emit(OpCodes.Ldloc, oFs);
            oil.Emit(OpCodes.Call, objGetInstanceIdRef);
            oil.Emit(OpCodes.Ldc_I4_3);
            oil.Emit(OpCodes.And);
            oil.Emit(OpCodes.Brfalse, oFsNext); // keep 25% of spectator wall spirits (~11 cheering around arena)
            oil.Emit(OpCodes.Ldloc, oFs);
            oil.Emit(OpCodes.Callvirt, getGoRef);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Callvirt, goSetActiveRef);
            oil.Append(oFsNext);
            oil.Emit(OpCodes.Ldc_I4_1);
            oil.Emit(OpCodes.Add);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Append(oFsCond);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Ldlen);
            oil.Emit(OpCodes.Conv_I4);
            oil.Emit(OpCodes.Blt, oFsBody);
            oil.Append(oAfterFs);
        }

        // Pass D: Switch all non-Player Rigidbodies to CollisionDetectionMode.Discrete (0) on low tier.
        // Eliminates continuous CCD sweeps across _FORESTMOTHER_BOSS's 65 moving tentacle colliders & 494+ enemies.
        var rbDef = physAsm.MainModule.GetType("UnityEngine.Rigidbody");
        var rbRef = mod.ImportReference(rbDef);
        var rbSetCcdRef = mod.ImportReference(rbDef.Methods.First(m => m.Name == "set_collisionDetectionMode" && m.Parameters.Count == 1));
        var oRb = new VariableDefinition(rbRef);
        optScene.Body.Variables.Add(oRb);

        var oAfterRb = oil.Create(OpCodes.Nop);
        var oRbCond = oil.Create(OpCodes.Ldloc, oI);
        var oRbNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldtoken, rbRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oObjArr);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Brfalse, oAfterRb);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oRbCond);
        var oRbBody = oil.Create(OpCodes.Ldloc, oObjArr);
        oil.Append(oRbBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, rbRef);
        oil.Emit(OpCodes.Stloc, oRb);
        oil.Emit(OpCodes.Ldloc, oRb);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oRbNext);
        oil.Emit(OpCodes.Ldloc, oRb);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Brfalse, oRbNext);
        oil.Emit(OpCodes.Ldloc, oRb);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldstr, "Player");
        oil.Emit(OpCodes.Callvirt, goCompareTagRef);
        oil.Emit(OpCodes.Brtrue, oRbNext);
        oil.Emit(OpCodes.Ldloc, oRb);
        oil.Emit(OpCodes.Ldc_I4_0); // CollisionDetectionMode.Discrete
        oil.Emit(OpCodes.Callvirt, rbSetCcdRef);
        oil.Append(oRbNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oRbCond);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oRbBody);
        oil.Append(oAfterRb);

        // Pass E: Thin _FORESTMOTHER_BOSS DamageDiversion Vine_* trigger CapsuleColliders (64 -> 24, keeping
        // base/every-3rd/tip segments B0/B1, B4, B7, B10, B13, B15/B16 with 2.45x extended height for gap-free coverage).
        // Do NOT attach per-bone kinematic Rigidbodies (profiling showed 32 kinematic RBs regress PhysX by +2.24 ms/frame
        // due to Transform::GetPosition/WritePose sync; pruning Layer 18 Tentacle vs Layer 8 World in PhysicsManager is far faster).
        var ddTypeOpt = mod.GetType("DamageDiversion");
        var colDef = physAsm.MainModule.GetType("UnityEngine.Collider");
        var colSetEnabledRef = mod.ImportReference(colDef.Methods.First(m => m.Name == "set_enabled" && m.Parameters.Count == 1));
        var capDef = physAsm.MainModule.GetType("UnityEngine.CapsuleCollider");
        var capRef = mod.ImportReference(capDef);
        var capGetHeightRef = mod.ImportReference(capDef.Methods.First(m => m.Name == "get_height" && m.Parameters.Count == 0));
        var capSetHeightRef = mod.ImportReference(capDef.Methods.First(m => m.Name == "set_height" && m.Parameters.Count == 1));
        if (ddTypeOpt != null)
        {
            var oDd = new VariableDefinition(ddTypeOpt);
            var oCap = new VariableDefinition(capRef);
            optScene.Body.Variables.Add(oDd);
            optScene.Body.Variables.Add(oCap);

            var oDdCond = oil.Create(OpCodes.Ldloc, oI);
            var oDdNext = oil.Create(OpCodes.Ldloc, oI);
            var oDdDisable = oil.Create(OpCodes.Ldloc, oCap);
            oil.Emit(OpCodes.Ldtoken, ddTypeOpt);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Call, findAllRef);
            oil.Emit(OpCodes.Stloc, oObjArr);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Brfalse, oAfterLowDecor);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Emit(OpCodes.Br, oDdCond);
            var oDdBody = oil.Create(OpCodes.Ldloc, oObjArr);
            oil.Append(oDdBody);
            oil.Emit(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldelem_Ref);
            oil.Emit(OpCodes.Isinst, ddTypeOpt);
            oil.Emit(OpCodes.Stloc, oDd);
            oil.Emit(OpCodes.Ldloc, oDd);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oDdNext);
            oil.Emit(OpCodes.Ldloc, oDd);
            oil.Emit(OpCodes.Callvirt, getGoRef);
            oil.Emit(OpCodes.Callvirt, goGetSceneRef);
            oil.Emit(OpCodes.Stloc, oScene);
            oil.Emit(OpCodes.Ldloca, oScene);
            oil.Emit(OpCodes.Call, sceneIsValidRef);
            oil.Emit(OpCodes.Brfalse, oDdNext);
            oil.Emit(OpCodes.Ldloc, oDd);
            oil.Emit(OpCodes.Callvirt, objGetNameRef);
            oil.Emit(OpCodes.Stloc, oName);
            oil.Emit(OpCodes.Ldloc, oName);
            oil.Emit(OpCodes.Brfalse, oDdNext);
            oil.Emit(OpCodes.Ldloc, oName);
            oil.Emit(OpCodes.Ldstr, "Vine_");
            oil.Emit(OpCodes.Callvirt, strStartsWithRef);
            oil.Emit(OpCodes.Brfalse, oDdNext);
            oil.Emit(OpCodes.Ldloc, oDd);
            oil.Emit(OpCodes.Ldstr, "CapsuleCollider");
            oil.Emit(OpCodes.Callvirt, getCompStrRef);
            oil.Emit(OpCodes.Isinst, capRef);
            oil.Emit(OpCodes.Stloc, oCap);
            oil.Emit(OpCodes.Ldloc, oCap);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oDdNext);
            foreach (string dropTag in new[] { "B2_", "B3_", "B5_", "B6_", "B8_", "B9_", "B11_", "B12_", "B14_" })
            {
                oil.Emit(OpCodes.Ldloc, oName);
                oil.Emit(OpCodes.Ldstr, dropTag);
                oil.Emit(OpCodes.Callvirt, strContainsRef);
                oil.Emit(OpCodes.Brtrue, oDdDisable);
            }
            // Kept vine segments (B0/B1, B4, B7, B10, B13, B15/B16): extend height 2.0 -> 4.9 once for gap-free hitbox
            oil.Emit(OpCodes.Ldloc, oCap);
            oil.Emit(OpCodes.Callvirt, capGetHeightRef);
            oil.Emit(OpCodes.Ldc_R4, 2.5f);
            oil.Emit(OpCodes.Bge_Un, oDdNext);
            oil.Emit(OpCodes.Ldloc, oCap);
            oil.Emit(OpCodes.Ldloc, oCap);
            oil.Emit(OpCodes.Callvirt, capGetHeightRef);
            oil.Emit(OpCodes.Ldc_R4, 2.45f);
            oil.Emit(OpCodes.Mul);
            oil.Emit(OpCodes.Callvirt, capSetHeightRef);
            oil.Emit(OpCodes.Br, oDdNext);
            // Dropped intermediate vine segments: disable collider
            oil.Append(oDdDisable);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Callvirt, colSetEnabledRef);
            oil.Append(oDdNext);
            oil.Emit(OpCodes.Ldc_I4_1);
            oil.Emit(OpCodes.Add);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Append(oDdCond);
            oil.Emit(OpCodes.Ldloc, oObjArr);
            oil.Emit(OpCodes.Ldlen);
            oil.Emit(OpCodes.Conv_I4);
            oil.Emit(OpCodes.Blt, oDdBody);
        }
        oil.Append(oAfterLowDecor);

        // Global Animator: non-Player Animators with SMR children -> CullCompletely (2)
        var animRef = mod.ImportReference(animDef);
        var oAfterAllAnim = oil.Create(OpCodes.Nop);
        var oAllAnimCond = oil.Create(OpCodes.Ldloc, oI);
        var oAllAnimNext = oil.Create(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldtoken, animRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Call, findAllRef);
        oil.Emit(OpCodes.Stloc, oObjArr);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Brfalse, oAfterAllAnim);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Emit(OpCodes.Br, oAllAnimCond);
        var oAllAnimBody = oil.Create(OpCodes.Ldloc, oObjArr);
        oil.Append(oAllAnimBody);
        oil.Emit(OpCodes.Ldloc, oI);
        oil.Emit(OpCodes.Ldelem_Ref);
        oil.Emit(OpCodes.Isinst, animRef);
        oil.Emit(OpCodes.Stloc, oAnim);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brtrue, oAllAnimNext);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Callvirt, goGetSceneRef);
        oil.Emit(OpCodes.Stloc, oScene);
        oil.Emit(OpCodes.Ldloca, oScene);
        oil.Emit(OpCodes.Call, sceneIsValidRef);
        oil.Emit(OpCodes.Brfalse, oAllAnimNext);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Callvirt, getGoRef);
        oil.Emit(OpCodes.Ldstr, "Player");
        oil.Emit(OpCodes.Callvirt, goCompareTagRef);
        oil.Emit(OpCodes.Brtrue, oAllAnimNext);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Ldstr, "PlayerGlobal");
        oil.Emit(OpCodes.Callvirt, getCompStrRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brtrue, oAllAnimNext);
        // Disable dead controller-less ladder_piece Animators (393 active in level22!)
        var oAnimNotLadder = oil.Create(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Callvirt, getAnimCtrlRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objEqRef);
        oil.Emit(OpCodes.Brfalse, oAnimNotLadder);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Callvirt, objGetNameRef);
        oil.Emit(OpCodes.Stloc, oName);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Brfalse, oAnimNotLadder);
        oil.Emit(OpCodes.Ldloc, oName);
        oil.Emit(OpCodes.Ldstr, "ladder_piece");
        oil.Emit(OpCodes.Callvirt, strStartsWithRef);
        oil.Emit(OpCodes.Brfalse, oAnimNotLadder);
        oil.Emit(OpCodes.Ldloc, oAnim);
        oil.Emit(OpCodes.Ldc_I4_0);
        oil.Emit(OpCodes.Callvirt, behSetEnabledRef);
        oil.Emit(OpCodes.Br, oAllAnimNext);
        // CullCompletely for Animators with SMR children or wind-plant scripts (GraveyardPoppy, etc.)
        var oAnimDoCull = oil.Create(OpCodes.Ldloc, oAnim);
        oil.Append(oAnimNotLadder);
        oil.Emit(OpCodes.Ldtoken, smrRef);
        oil.Emit(OpCodes.Call, getTypeFromHandleRef);
        oil.Emit(OpCodes.Callvirt, getCompInChildSingleRef);
        oil.Emit(OpCodes.Ldnull);
        oil.Emit(OpCodes.Call, objNeqRef);
        oil.Emit(OpCodes.Brtrue, oAnimDoCull);
        foreach (string wComp in new[] { "CardinalWindObject", "WindObject", "BushWobble" })
        {
            oil.Emit(OpCodes.Ldloc, oAnim);
            oil.Emit(OpCodes.Ldstr, wComp);
            oil.Emit(OpCodes.Callvirt, getCompStrRef);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objNeqRef);
            oil.Emit(OpCodes.Brtrue, oAnimDoCull);
        }
        oil.Emit(OpCodes.Br, oAllAnimNext);
        oil.Append(oAnimDoCull);
        oil.Emit(OpCodes.Ldc_I4_2); // AnimatorCullingMode.CullCompletely
        oil.Emit(OpCodes.Callvirt, setAnimCullRef);
        oil.Append(oAllAnimNext);
        oil.Emit(OpCodes.Ldc_I4_1);
        oil.Emit(OpCodes.Add);
        oil.Emit(OpCodes.Stloc, oI);
        oil.Append(oAllAnimCond);
        oil.Emit(OpCodes.Ldloc, oObjArr);
        oil.Emit(OpCodes.Ldlen);
        oil.Emit(OpCodes.Conv_I4);
        oil.Emit(OpCodes.Blt, oAllAnimBody);
        oil.Append(oAfterAllAnim);

        // Inject RestoreAnimatorTree(Object) & RestoreDirectorAnimators() so Timeline / Cutscene
        // Animators (both hierarchy children and external PlayableDirector scene bindings) are never
        // left in CullCompletely / CullUpdateTransforms mode (prevents Unity 2019.4 PlayableGraph stalls).
        var goGetCompsInChildBoolRef = mod.ImportReference(goDef.Methods.First(m =>
            m.Name == "GetComponentsInChildren" && m.Parameters.Count == 2 &&
            m.Parameters[0].ParameterType.FullName == "System.Type" &&
            m.Parameters[1].ParameterType.FullName == "System.Boolean"));
        var compRef = mod.ImportReference(compDef);
        var goRef = mod.ImportReference(goDef);

        var restoreTree = new MethodDefinition(
            "RestoreAnimatorTree",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        restoreTree.Parameters.Add(new ParameterDefinition("target", ParameterAttributes.None, objRef));
        restoreTree.Body.InitLocals = true;
        var rtAnim = new VariableDefinition(animRef);
        var rtGo = new VariableDefinition(goRef);
        var rtComp = new VariableDefinition(compRef);
        var rtArr = new VariableDefinition(new ArrayType(compRef));
        var rtIdx = new VariableDefinition(mod.TypeSystem.Int32);
        restoreTree.Body.Variables.Add(rtAnim);
        restoreTree.Body.Variables.Add(rtGo);
        restoreTree.Body.Variables.Add(rtComp);
        restoreTree.Body.Variables.Add(rtArr);
        restoreTree.Body.Variables.Add(rtIdx);
        var rtil = restoreTree.Body.GetILProcessor();
        var rtRet = rtil.Create(OpCodes.Ret);
        var rtCheckGo = rtil.Create(OpCodes.Ldarg_0);
        var rtHaveGo = rtil.Create(OpCodes.Ldloc, rtGo);
        var rtLoopCond = rtil.Create(OpCodes.Ldloc, rtIdx);
        var rtLoopNext = rtil.Create(OpCodes.Ldloc, rtIdx);

        rtil.Emit(OpCodes.Ldarg_0);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objEqRef);
        rtil.Emit(OpCodes.Brtrue, rtRet);

        rtil.Emit(OpCodes.Ldarg_0);
        rtil.Emit(OpCodes.Isinst, animRef);
        rtil.Emit(OpCodes.Stloc, rtAnim);
        rtil.Emit(OpCodes.Ldloc, rtAnim);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objEqRef);
        rtil.Emit(OpCodes.Brtrue, rtCheckGo);
        rtil.Emit(OpCodes.Ldloc, rtAnim);
        rtil.Emit(OpCodes.Ldc_I4_0); // AnimatorCullingMode.AlwaysAnimate
        rtil.Emit(OpCodes.Callvirt, setAnimCullRef);
        rtil.Emit(OpCodes.Ret);

        rtil.Append(rtCheckGo);
        rtil.Emit(OpCodes.Isinst, goRef);
        rtil.Emit(OpCodes.Stloc, rtGo);
        rtil.Emit(OpCodes.Ldloc, rtGo);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objNeqRef);
        rtil.Emit(OpCodes.Brtrue, rtHaveGo);
        rtil.Emit(OpCodes.Ldarg_0);
        rtil.Emit(OpCodes.Isinst, compRef);
        rtil.Emit(OpCodes.Stloc, rtComp);
        rtil.Emit(OpCodes.Ldloc, rtComp);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objEqRef);
        rtil.Emit(OpCodes.Brtrue, rtRet);
        rtil.Emit(OpCodes.Ldloc, rtComp);
        rtil.Emit(OpCodes.Callvirt, getGoRef);
        rtil.Emit(OpCodes.Stloc, rtGo);

        rtil.Append(rtHaveGo);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objEqRef);
        rtil.Emit(OpCodes.Brtrue, rtRet);
        rtil.Emit(OpCodes.Ldloc, rtGo);
        rtil.Emit(OpCodes.Ldtoken, animRef);
        rtil.Emit(OpCodes.Call, getTypeFromHandleRef);
        rtil.Emit(OpCodes.Ldc_I4_1); // includeInactive = true
        rtil.Emit(OpCodes.Callvirt, goGetCompsInChildBoolRef);
        rtil.Emit(OpCodes.Stloc, rtArr);
        rtil.Emit(OpCodes.Ldloc, rtArr);
        rtil.Emit(OpCodes.Brfalse, rtRet);
        rtil.Emit(OpCodes.Ldc_I4_0);
        rtil.Emit(OpCodes.Stloc, rtIdx);
        rtil.Emit(OpCodes.Br, rtLoopCond);

        var rtLoopBody = rtil.Create(OpCodes.Ldloc, rtArr);
        rtil.Append(rtLoopBody);
        rtil.Emit(OpCodes.Ldloc, rtIdx);
        rtil.Emit(OpCodes.Ldelem_Ref);
        rtil.Emit(OpCodes.Isinst, animRef);
        rtil.Emit(OpCodes.Stloc, rtAnim);
        rtil.Emit(OpCodes.Ldloc, rtAnim);
        rtil.Emit(OpCodes.Ldnull);
        rtil.Emit(OpCodes.Call, objEqRef);
        rtil.Emit(OpCodes.Brtrue, rtLoopNext);
        rtil.Emit(OpCodes.Ldloc, rtAnim);
        rtil.Emit(OpCodes.Ldc_I4_0); // AnimatorCullingMode.AlwaysAnimate
        rtil.Emit(OpCodes.Callvirt, setAnimCullRef);

        rtil.Append(rtLoopNext);
        rtil.Emit(OpCodes.Ldc_I4_1);
        rtil.Emit(OpCodes.Add);
        rtil.Emit(OpCodes.Stloc, rtIdx);
        rtil.Append(rtLoopCond);
        rtil.Emit(OpCodes.Ldloc, rtArr);
        rtil.Emit(OpCodes.Ldlen);
        rtil.Emit(OpCodes.Conv_I4);
        rtil.Emit(OpCodes.Blt, rtLoopBody);
        rtil.Append(rtRet);
        WidenShortBranches(restoreTree.Body);
        rtType.Methods.Add(restoreTree);

        var pdDef = dirAsm.MainModule.GetType("UnityEngine.Playables.PlayableDirector");
        var pdRef = mod.ImportReference(pdDef);
        var pdGetAssetRef = mod.ImportReference(pdDef.Methods.First(m => m.Name == "get_playableAsset" && m.Parameters.Count == 0));
        var pdGetBindingRef = mod.ImportReference(pdDef.Methods.First(m => m.Name == "GetGenericBinding" && m.Parameters.Count == 1));
        var pdGetPlayOnAwakeRef = mod.ImportReference(pdDef.Methods.First(m => m.Name == "get_playOnAwake" && m.Parameters.Count == 0));
        var pdGetStateRef = mod.ImportReference(pdDef.Methods.First(m => m.Name == "get_state" && m.Parameters.Count == 0));
        var paDef = coreAsm.MainModule.GetType("UnityEngine.Playables.PlayableAsset");
        var paRef = mod.ImportReference(paDef);
        var paGetOutputsRef = mod.ImportReference(paDef.Methods.First(m => m.Name == "get_outputs" && m.Parameters.Count == 0));
        var pbDef = coreAsm.MainModule.GetType("UnityEngine.Playables.PlayableBinding");
        var pbRef = mod.ImportReference(pbDef);
        var pbGetSrcRef = mod.ImportReference(pbDef.Methods.First(m => m.Name == "get_sourceObject" && m.Parameters.Count == 0));
        var ienumDef = mscorlibAsm.MainModule.GetType("System.Collections.IEnumerable");
        var ienumGetEnumRef = mod.ImportReference(ienumDef.Methods.First(m => m.Name == "GetEnumerator" && m.Parameters.Count == 0));
        var ienmDef = mscorlibAsm.MainModule.GetType("System.Collections.IEnumerator");
        var ienmRef = mod.ImportReference(ienmDef);
        var ienmMoveNextRef = mod.ImportReference(ienmDef.Methods.First(m => m.Name == "MoveNext" && m.Parameters.Count == 0));
        var ienmGetCurrentRef = mod.ImportReference(ienmDef.Methods.First(m => m.Name == "get_Current" && m.Parameters.Count == 0));
        var idispDef = mscorlibAsm.MainModule.GetType("System.IDisposable");
        var idispRef = mod.ImportReference(idispDef);
        var idispDisposeRef = mod.ImportReference(idispDef.Methods.First(m => m.Name == "Dispose" && m.Parameters.Count == 0));

        // RestoreDirector(PlayableDirector pd): restore hierarchy + external bindings lazily on Play() or when playOnAwake/Playing
        var restoreDir = new MethodDefinition(
            "RestoreDirector",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        restoreDir.Parameters.Add(new ParameterDefinition("pd", ParameterAttributes.None, pdRef));
        restoreDir.Body.InitLocals = true;
        var rddAsset = new VariableDefinition(paRef);
        var rddOutputs = new VariableDefinition(mod.ImportReference(ienumDef));
        var rddEn = new VariableDefinition(ienmRef);
        var rddCur = new VariableDefinition(mod.TypeSystem.Object);
        var rddPb = new VariableDefinition(pbRef);
        var rddSrc = new VariableDefinition(objRef);
        var rddDisp = new VariableDefinition(idispRef);
        restoreDir.Body.Variables.Add(rddAsset);
        restoreDir.Body.Variables.Add(rddOutputs);
        restoreDir.Body.Variables.Add(rddEn);
        restoreDir.Body.Variables.Add(rddCur);
        restoreDir.Body.Variables.Add(rddPb);
        restoreDir.Body.Variables.Add(rddSrc);
        restoreDir.Body.Variables.Add(rddDisp);
        var rdi = restoreDir.Body.GetILProcessor();
        var rddRet = rdi.Create(OpCodes.Ret);

        rdi.Emit(OpCodes.Ldarg_0);
        rdi.Emit(OpCodes.Ldnull);
        rdi.Emit(OpCodes.Call, objEqRef);
        rdi.Emit(OpCodes.Brtrue, rddRet);

        // 1) Restore all Animators inside the PlayableDirector hierarchy (incl. inactive)
        rdi.Emit(OpCodes.Ldarg_0);
        rdi.Emit(OpCodes.Call, restoreTree);

        // 2) Restore all external bound Animators / GameObjects from playableAsset.outputs
        rdi.Emit(OpCodes.Ldarg_0);
        rdi.Emit(OpCodes.Callvirt, pdGetAssetRef);
        rdi.Emit(OpCodes.Stloc, rddAsset);
        rdi.Emit(OpCodes.Ldloc, rddAsset);
        rdi.Emit(OpCodes.Ldnull);
        rdi.Emit(OpCodes.Call, objEqRef);
        rdi.Emit(OpCodes.Brtrue, rddRet);
        rdi.Emit(OpCodes.Ldloc, rddAsset);
        rdi.Emit(OpCodes.Callvirt, paGetOutputsRef);
        rdi.Emit(OpCodes.Stloc, rddOutputs);
        rdi.Emit(OpCodes.Ldloc, rddOutputs);
        rdi.Emit(OpCodes.Brfalse, rddRet);
        rdi.Emit(OpCodes.Ldloc, rddOutputs);
        rdi.Emit(OpCodes.Callvirt, ienumGetEnumRef);
        rdi.Emit(OpCodes.Stloc, rddEn);
        rdi.Emit(OpCodes.Ldloc, rddEn);
        rdi.Emit(OpCodes.Brfalse, rddRet);

        var enCond = rdi.Create(OpCodes.Ldloc, rddEn);
        var enBody = rdi.Create(OpCodes.Ldloc, rddEn);
        var tryStart = rdi.Create(OpCodes.Br, enCond);
        rdi.Append(tryStart);
        rdi.Append(enBody);
        rdi.Emit(OpCodes.Callvirt, ienmGetCurrentRef);
        rdi.Emit(OpCodes.Stloc, rddCur);
        rdi.Emit(OpCodes.Ldloc, rddCur);
        rdi.Emit(OpCodes.Brfalse, enCond);
        rdi.Emit(OpCodes.Ldloc, rddCur);
        rdi.Emit(OpCodes.Unbox_Any, pbRef);
        rdi.Emit(OpCodes.Stloc, rddPb);
        rdi.Emit(OpCodes.Ldloca, rddPb);
        rdi.Emit(OpCodes.Call, pbGetSrcRef);
        rdi.Emit(OpCodes.Stloc, rddSrc);
        rdi.Emit(OpCodes.Ldloc, rddSrc);
        rdi.Emit(OpCodes.Ldnull);
        rdi.Emit(OpCodes.Call, objEqRef);
        rdi.Emit(OpCodes.Brtrue, enCond);
        rdi.Emit(OpCodes.Ldarg_0);
        rdi.Emit(OpCodes.Ldloc, rddSrc);
        rdi.Emit(OpCodes.Callvirt, pdGetBindingRef);
        rdi.Emit(OpCodes.Call, restoreTree);
        rdi.Append(enCond);
        rdi.Emit(OpCodes.Callvirt, ienmMoveNextRef);
        rdi.Emit(OpCodes.Brtrue, enBody);
        rdi.Emit(OpCodes.Leave, rddRet);

        var finallyStart = rdi.Create(OpCodes.Ldloc, rddEn);
        var finallyEnd = rdi.Create(OpCodes.Endfinally);
        rdi.Append(finallyStart);
        rdi.Emit(OpCodes.Isinst, idispRef);
        rdi.Emit(OpCodes.Stloc, rddDisp);
        rdi.Emit(OpCodes.Ldloc, rddDisp);
        rdi.Emit(OpCodes.Brfalse, finallyEnd);
        rdi.Emit(OpCodes.Ldloc, rddDisp);
        rdi.Emit(OpCodes.Callvirt, idispDisposeRef);
        rdi.Append(finallyEnd);

        restoreDir.Body.ExceptionHandlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = rddRet,
        });

        rdi.Append(rddRet);
        WidenShortBranches(restoreDir.Body);
        rtType.Methods.Add(restoreDir);

        // Lazy RestoreDirectorAnimators(): only restore directors that are playOnAwake or currently Playing (1)
        // so idle cutscenes (24 PlayableDirectors / 330 bindings in level22) stay CullCompletely until Play()!
        var restoreDirs = new MethodDefinition(
            "RestoreDirectorAnimators",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        restoreDirs.Body.InitLocals = true;
        var rdArr = new VariableDefinition(new ArrayType(objRef));
        var rdI = new VariableDefinition(mod.TypeSystem.Int32);
        var rdPd = new VariableDefinition(pdRef);
        var rdScene = new VariableDefinition(sceneRef);
        restoreDirs.Body.Variables.Add(rdArr);
        restoreDirs.Body.Variables.Add(rdI);
        restoreDirs.Body.Variables.Add(rdPd);
        restoreDirs.Body.Variables.Add(rdScene);
        var rdil = restoreDirs.Body.GetILProcessor();
        var rdRet = rdil.Create(OpCodes.Ret);
        var rdCond = rdil.Create(OpCodes.Ldloc, rdI);
        var rdNext = rdil.Create(OpCodes.Ldloc, rdI);
        var rdDoRestore = rdil.Create(OpCodes.Ldloc, rdPd);

        rdil.Emit(OpCodes.Ldtoken, pdRef);
        rdil.Emit(OpCodes.Call, getTypeFromHandleRef);
        rdil.Emit(OpCodes.Call, findAllRef);
        rdil.Emit(OpCodes.Stloc, rdArr);
        rdil.Emit(OpCodes.Ldloc, rdArr);
        rdil.Emit(OpCodes.Brfalse, rdRet);
        rdil.Emit(OpCodes.Ldc_I4_0);
        rdil.Emit(OpCodes.Stloc, rdI);
        rdil.Emit(OpCodes.Br, rdCond);

        var rdBody = rdil.Create(OpCodes.Ldloc, rdArr);
        rdil.Append(rdBody);
        rdil.Emit(OpCodes.Ldloc, rdI);
        rdil.Emit(OpCodes.Ldelem_Ref);
        rdil.Emit(OpCodes.Isinst, pdRef);
        rdil.Emit(OpCodes.Stloc, rdPd);
        rdil.Emit(OpCodes.Ldloc, rdPd);
        rdil.Emit(OpCodes.Ldnull);
        rdil.Emit(OpCodes.Call, objEqRef);
        rdil.Emit(OpCodes.Brtrue, rdNext);
        rdil.Emit(OpCodes.Ldloc, rdPd);
        rdil.Emit(OpCodes.Callvirt, getGoRef);
        rdil.Emit(OpCodes.Callvirt, goGetSceneRef);
        rdil.Emit(OpCodes.Stloc, rdScene);
        rdil.Emit(OpCodes.Ldloca, rdScene);
        rdil.Emit(OpCodes.Call, sceneIsValidRef);
        rdil.Emit(OpCodes.Brfalse, rdNext);
        rdil.Emit(OpCodes.Ldloc, rdPd);
        rdil.Emit(OpCodes.Callvirt, pdGetPlayOnAwakeRef);
        rdil.Emit(OpCodes.Brtrue, rdDoRestore);
        rdil.Emit(OpCodes.Ldloc, rdPd);
        rdil.Emit(OpCodes.Callvirt, pdGetStateRef);
        rdil.Emit(OpCodes.Ldc_I4_1); // PlayState.Playing
        rdil.Emit(OpCodes.Bne_Un, rdNext);
        rdil.Append(rdDoRestore);
        rdil.Emit(OpCodes.Call, restoreDir);

        rdil.Append(rdNext);
        rdil.Emit(OpCodes.Ldc_I4_1);
        rdil.Emit(OpCodes.Add);
        rdil.Emit(OpCodes.Stloc, rdI);
        rdil.Append(rdCond);
        rdil.Emit(OpCodes.Ldloc, rdArr);
        rdil.Emit(OpCodes.Ldlen);
        rdil.Emit(OpCodes.Conv_I4);
        rdil.Emit(OpCodes.Blt, rdBody);
        rdil.Append(rdRet);
        WidenShortBranches(restoreDirs.Body);
        rtType.Methods.Add(restoreDirs);

        if (npcAnimDef != null && npcAnimField != null)
        {
            var oDone = oil.Create(OpCodes.Call, restoreDirs);
            var oNpcCond = oil.Create(OpCodes.Ldloc, oI);
            var oNpcNext = oil.Create(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldtoken, npcAnimDef);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Call, findObjsRef);
            oil.Emit(OpCodes.Stloc, oNpcs);
            oil.Emit(OpCodes.Ldloc, oNpcs);
            oil.Emit(OpCodes.Brfalse, oDone);
            oil.Emit(OpCodes.Ldc_I4_0);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Emit(OpCodes.Br, oNpcCond);

            var oNpcBody = oil.Create(OpCodes.Ldloc, oNpcs);
            oil.Append(oNpcBody);
            oil.Emit(OpCodes.Ldloc, oI);
            oil.Emit(OpCodes.Ldelem_Ref);
            oil.Emit(OpCodes.Isinst, npcAnimDef);
            oil.Emit(OpCodes.Stloc, oNpc);
            oil.Emit(OpCodes.Ldloc, oNpc);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oNpcNext);

            oil.Emit(OpCodes.Ldloc, oNpc);
            oil.Emit(OpCodes.Ldfld, npcAnimField);
            oil.Emit(OpCodes.Stloc, oAnim);
            oil.Emit(OpCodes.Ldloc, oAnim);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objEqRef);
            oil.Emit(OpCodes.Brtrue, oNpcNext);
            // Fallback CullUpdateTransforms (1) only if Animator has no SkinnedMeshRenderer child
            oil.Emit(OpCodes.Ldloc, oAnim);
            oil.Emit(OpCodes.Ldtoken, smrRef);
            oil.Emit(OpCodes.Call, getTypeFromHandleRef);
            oil.Emit(OpCodes.Callvirt, getCompInChildSingleRef);
            oil.Emit(OpCodes.Ldnull);
            oil.Emit(OpCodes.Call, objNeqRef);
            oil.Emit(OpCodes.Brtrue, oNpcNext);
            oil.Emit(OpCodes.Ldloc, oAnim);
            oil.Emit(OpCodes.Ldc_I4_1); // AnimatorCullingMode.CullUpdateTransforms
            oil.Emit(OpCodes.Callvirt, setAnimCullRef);

            oil.Append(oNpcNext);
            oil.Emit(OpCodes.Ldc_I4_1);
            oil.Emit(OpCodes.Add);
            oil.Emit(OpCodes.Stloc, oI);
            oil.Append(oNpcCond);
            oil.Emit(OpCodes.Ldloc, oNpcs);
            oil.Emit(OpCodes.Ldlen);
            oil.Emit(OpCodes.Conv_I4);
            oil.Emit(OpCodes.Blt, oNpcBody);
            oil.Append(oDone);
            oil.Emit(OpCodes.Ret);
        }
        else
        {
            oil.Emit(OpCodes.Call, restoreDirs);
            oil.Emit(OpCodes.Ret);
        }
        WidenShortBranches(optScene.Body);
        rtType.Methods.Add(optScene);

        // Inject ButtonPrompt.SetPortActive(bool active) helper (no new fields!)
        var goGetCompStrRef = mod.ImportReference(goDef.Methods.First(m =>
            m.Name == "GetComponent" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var bpType = mod.GetType("ButtonPrompt");
        var bpCanvasField = bpType?.Fields.FirstOrDefault(f => f.Name == "canvas");
        MethodDefinition bpSetPortActive = null;
        if (bpType != null && bpCanvasField != null)
        {
            bpSetPortActive = bpType.Methods.FirstOrDefault(m => m.Name == "SetPortActive");
            if (bpSetPortActive == null)
            {
                bpSetPortActive = new MethodDefinition(
                    "SetPortActive",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                bpSetPortActive.Parameters.Add(new ParameterDefinition("active", ParameterAttributes.None, mod.TypeSystem.Boolean));
                bpSetPortActive.Body.InitLocals = true;
                var bpBeh = new VariableDefinition(behRef);
                bpSetPortActive.Body.Variables.Add(bpBeh);
                var bpil = bpSetPortActive.Body.GetILProcessor();
                var lblSelf = bpil.Create(OpCodes.Ldarg_0);
                bpil.Emit(OpCodes.Ldarg_0);
                bpil.Emit(OpCodes.Ldfld, bpCanvasField);
                bpil.Emit(OpCodes.Ldnull);
                bpil.Emit(OpCodes.Call, objNeqRef);
                bpil.Emit(OpCodes.Brfalse, lblSelf);
                bpil.Emit(OpCodes.Ldarg_0);
                bpil.Emit(OpCodes.Ldfld, bpCanvasField);
                bpil.Emit(OpCodes.Ldstr, "Canvas");
                bpil.Emit(OpCodes.Callvirt, goGetCompStrRef);
                bpil.Emit(OpCodes.Isinst, behRef);
                bpil.Emit(OpCodes.Stloc, bpBeh);
                bpil.Emit(OpCodes.Ldloc, bpBeh);
                bpil.Emit(OpCodes.Ldnull);
                bpil.Emit(OpCodes.Call, objNeqRef);
                bpil.Emit(OpCodes.Brfalse, lblSelf);
                bpil.Emit(OpCodes.Ldloc, bpBeh);
                bpil.Emit(OpCodes.Ldarg_1);
                bpil.Emit(OpCodes.Callvirt, behSetEnabledRef);
                bpil.Append(lblSelf);
                bpil.Emit(OpCodes.Ldarg_1);
                bpil.Emit(OpCodes.Callvirt, behSetEnabledRef);
                bpil.Emit(OpCodes.Ret);
                WidenShortBranches(bpSetPortActive.Body);
                bpType.Methods.Add(bpSetPortActive);
            }
        }

        // RefreshLocalizedTexts(): re-enable LocTextTMP, LanguageFontSize, & ButtonPrompt when language changes
        // IMPORTANT: never alter LocTextTMP.done visibility (breaks TypeTree-less MonoBehaviour deserialization in level0!).
        var locType = mod.GetType("LocTextTMP");
        var locDoneField = locType?.Fields.FirstOrDefault(f => f.Name == "done");
        MethodDefinition locResetMethod = null;
        if (locType != null && locDoneField != null)
        {
            locResetMethod = locType.Methods.FirstOrDefault(m => m.Name == "ResetForPort");
            if (locResetMethod == null)
            {
                locResetMethod = new MethodDefinition(
                    "ResetForPort",
                    MethodAttributes.Public | MethodAttributes.HideBySig,
                    mod.TypeSystem.Void);
                var rpil = locResetMethod.Body.GetILProcessor();
                rpil.Emit(OpCodes.Ldarg_0);
                rpil.Emit(OpCodes.Ldc_I4_0);
                rpil.Emit(OpCodes.Stfld, locDoneField);
                rpil.Emit(OpCodes.Ldarg_0);
                rpil.Emit(OpCodes.Ldc_I4_1);
                rpil.Emit(OpCodes.Call, behSetEnabledRef);
                rpil.Emit(OpCodes.Ret);
                locType.Methods.Add(locResetMethod);
            }
        }
        var lfsType = mod.GetType("LanguageFontSize");

        var refreshLoc = new MethodDefinition(
            "RefreshLocalizedTexts",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        refreshLoc.Body.InitLocals = true;
        var lArr = new VariableDefinition(new ArrayType(objRef));
        var lI = new VariableDefinition(mod.TypeSystem.Int32);
        var lLoc = new VariableDefinition(locType ?? objRef);
        var lLfs = new VariableDefinition(lfsType ?? objRef);
        refreshLoc.Body.Variables.Add(lArr);
        refreshLoc.Body.Variables.Add(lI);
        refreshLoc.Body.Variables.Add(lLoc);
        refreshLoc.Body.Variables.Add(lLfs);
        var lil = refreshLoc.Body.GetILProcessor();

        if (locType != null && locResetMethod != null)
        {
            var lAfter1 = lil.Create(OpCodes.Nop);
            var lCond1 = lil.Create(OpCodes.Ldloc, lI);
            var lNext1 = lil.Create(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldtoken, locType);
            lil.Emit(OpCodes.Call, getTypeFromHandleRef);
            lil.Emit(OpCodes.Call, findAllRef);
            lil.Emit(OpCodes.Stloc, lArr);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Brfalse, lAfter1);
            lil.Emit(OpCodes.Ldc_I4_0);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Emit(OpCodes.Br, lCond1);
            var lBody1 = lil.Create(OpCodes.Ldloc, lArr);
            lil.Append(lBody1);
            lil.Emit(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldelem_Ref);
            lil.Emit(OpCodes.Isinst, locType);
            lil.Emit(OpCodes.Stloc, lLoc);
            lil.Emit(OpCodes.Ldloc, lLoc);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, objEqRef);
            lil.Emit(OpCodes.Brtrue, lNext1);
            lil.Emit(OpCodes.Ldloc, lLoc);
            lil.Emit(OpCodes.Callvirt, locResetMethod);
            lil.Append(lNext1);
            lil.Emit(OpCodes.Ldc_I4_1);
            lil.Emit(OpCodes.Add);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Append(lCond1);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Ldlen);
            lil.Emit(OpCodes.Conv_I4);
            lil.Emit(OpCodes.Blt, lBody1);
            lil.Append(lAfter1);
        }
        if (lfsType != null)
        {
            var lAfter2 = lil.Create(OpCodes.Nop);
            var lCond2 = lil.Create(OpCodes.Ldloc, lI);
            var lNext2 = lil.Create(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldtoken, lfsType);
            lil.Emit(OpCodes.Call, getTypeFromHandleRef);
            lil.Emit(OpCodes.Call, findAllRef);
            lil.Emit(OpCodes.Stloc, lArr);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Brfalse, lAfter2);
            lil.Emit(OpCodes.Ldc_I4_0);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Emit(OpCodes.Br, lCond2);
            var lBody2 = lil.Create(OpCodes.Ldloc, lArr);
            lil.Append(lBody2);
            lil.Emit(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldelem_Ref);
            lil.Emit(OpCodes.Isinst, lfsType);
            lil.Emit(OpCodes.Stloc, lLfs);
            lil.Emit(OpCodes.Ldloc, lLfs);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, objEqRef);
            lil.Emit(OpCodes.Brtrue, lNext2);
            lil.Emit(OpCodes.Ldloc, lLfs);
            lil.Emit(OpCodes.Ldc_I4_1);
            lil.Emit(OpCodes.Callvirt, behSetEnabledRef);
            lil.Append(lNext2);
            lil.Emit(OpCodes.Ldc_I4_1);
            lil.Emit(OpCodes.Add);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Append(lCond2);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Ldlen);
            lil.Emit(OpCodes.Conv_I4);
            lil.Emit(OpCodes.Blt, lBody2);
            lil.Append(lAfter2);
        }
        if (bpType != null && bpSetPortActive != null)
        {
            var lBp = new VariableDefinition(bpType);
            refreshLoc.Body.Variables.Add(lBp);
            var lDone3 = lil.Create(OpCodes.Ret);
            var lCond3 = lil.Create(OpCodes.Ldloc, lI);
            var lNext3 = lil.Create(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldtoken, bpType);
            lil.Emit(OpCodes.Call, getTypeFromHandleRef);
            lil.Emit(OpCodes.Call, findAllRef);
            lil.Emit(OpCodes.Stloc, lArr);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Brfalse, lDone3);
            lil.Emit(OpCodes.Ldc_I4_0);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Emit(OpCodes.Br, lCond3);
            var lBody3 = lil.Create(OpCodes.Ldloc, lArr);
            lil.Append(lBody3);
            lil.Emit(OpCodes.Ldloc, lI);
            lil.Emit(OpCodes.Ldelem_Ref);
            lil.Emit(OpCodes.Isinst, bpType);
            lil.Emit(OpCodes.Stloc, lBp);
            lil.Emit(OpCodes.Ldloc, lBp);
            lil.Emit(OpCodes.Ldnull);
            lil.Emit(OpCodes.Call, objEqRef);
            lil.Emit(OpCodes.Brtrue, lNext3);
            lil.Emit(OpCodes.Ldloc, lBp);
            lil.Emit(OpCodes.Ldc_I4_1);
            lil.Emit(OpCodes.Callvirt, bpSetPortActive);
            lil.Append(lNext3);
            lil.Emit(OpCodes.Ldc_I4_1);
            lil.Emit(OpCodes.Add);
            lil.Emit(OpCodes.Stloc, lI);
            lil.Append(lCond3);
            lil.Emit(OpCodes.Ldloc, lArr);
            lil.Emit(OpCodes.Ldlen);
            lil.Emit(OpCodes.Conv_I4);
            lil.Emit(OpCodes.Blt, lBody3);
            lil.Append(lDone3);
        }
        else
        {
            lil.Emit(OpCodes.Ret);
        }
        WidenShortBranches(refreshLoc.Body);
        rtType.Methods.Add(refreshLoc);

        // OnSceneSettled(): OptimizeSceneCamerasAndNpcs(); UnloadUnusedCjkAtlases(); ReleaseVisualMeshCpuCopies(); Resources.UnloadUnusedAssets(); GC.Collect();
        var settled = new MethodDefinition(
            "OnSceneSettled",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        var sil = settled.Body.GetILProcessor();
        sil.Emit(OpCodes.Call, optScene);
        sil.Emit(OpCodes.Call, unloadCjk);
        sil.Emit(OpCodes.Call, release);
        sil.Emit(OpCodes.Call, unloadUnusedRef);
        sil.Emit(OpCodes.Pop);
        sil.Emit(OpCodes.Call, gcCollectRef);
        sil.Emit(OpCodes.Ret);
        rtType.Methods.Add(settled);

        // Redeemer Combat Focus Mode: pause off-arena MainRoom/_CONTENTS subtrees & intro cutscene
        // during the locked balcony fight on non-high tiers (0 cross-refs from _REDEEMER_STUFF).
        var goFindRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "Find" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var goGetActiveSelfRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "get_activeSelf" && m.Parameters.Count == 0));
        var transFindRef = mod.ImportReference(transDef.Methods.First(m => m.Name == "Find" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var transGetChildCountRef = mod.ImportReference(transDef.Methods.First(m => m.Name == "get_childCount" && m.Parameters.Count == 0));
        var transGetChildRef = mod.ImportReference(transDef.Methods.First(m => m.Name == "GetChild" && m.Parameters.Count == 1));

        var redPausedField = new FieldDefinition("_redeemerPaused", FieldAttributes.Private | FieldAttributes.Static, new ArrayType(goRef));
        var redPausedCountField = new FieldDefinition("_redeemerPausedCount", FieldAttributes.Private | FieldAttributes.Static, mod.TypeSystem.Int32);
        var redFocusActiveField = new FieldDefinition("_redeemerFocusActive", FieldAttributes.Private | FieldAttributes.Static, mod.TypeSystem.Boolean);
        rtType.Fields.Add(redPausedField);
        rtType.Fields.Add(redPausedCountField);
        rtType.Fields.Add(redFocusActiveField);

        var clearRedFocus = new MethodDefinition(
            "ClearRedeemerFocusState",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        {
            var cril = clearRedFocus.Body.GetILProcessor();
            cril.Emit(OpCodes.Ldc_I4_0);
            cril.Emit(OpCodes.Stsfld, redFocusActiveField);
            cril.Emit(OpCodes.Ldc_I4_0);
            cril.Emit(OpCodes.Stsfld, redPausedCountField);
            cril.Emit(OpCodes.Ldnull);
            cril.Emit(OpCodes.Stsfld, redPausedField);
            cril.Emit(OpCodes.Ret);
        }
        rtType.Methods.Add(clearRedFocus);

        oClearPlaceholder.OpCode = OpCodes.Call;
        oClearPlaceholder.Operand = clearRedFocus;

        var enterRedFocus = new MethodDefinition(
            "EnterRedeemerFocus",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        enterRedFocus.Body.InitLocals = true;
        {
            var sceneMgrDef = coreAsm.MainModule.GetType("UnityEngine.SceneManagement.SceneManager");
            var getActiveSceneRef = mod.ImportReference(sceneMgrDef.Methods.First(m => m.Name == "GetActiveScene" && m.Parameters.Count == 0));
            var sceneGetRootsRef = mod.ImportReference(sceneDef.Methods.First(m => m.Name == "GetRootGameObjects" && m.Parameters.Count == 0));

            var vMain = new VariableDefinition(goRef);
            var vContents = new VariableDefinition(transRef);
            var vChildCount = new VariableDefinition(mod.TypeSystem.Int32);
            var vIdx = new VariableDefinition(mod.TypeSystem.Int32);
            var vChild = new VariableDefinition(goRef);
            var vName = new VariableDefinition(mod.TypeSystem.String);
            var vIntro = new VariableDefinition(goRef);
            var vCnt = new VariableDefinition(mod.TypeSystem.Int32);
            var vScene = new VariableDefinition(sceneRef);
            var vRoots = new VariableDefinition(new ArrayType(goRef));
            var vLc = new VariableDefinition(transRef);
            enterRedFocus.Body.Variables.Add(vMain);
            enterRedFocus.Body.Variables.Add(vContents);
            enterRedFocus.Body.Variables.Add(vChildCount);
            enterRedFocus.Body.Variables.Add(vIdx);
            enterRedFocus.Body.Variables.Add(vChild);
            enterRedFocus.Body.Variables.Add(vName);
            enterRedFocus.Body.Variables.Add(vIntro);
            enterRedFocus.Body.Variables.Add(vCnt);
            enterRedFocus.Body.Variables.Add(vScene);
            enterRedFocus.Body.Variables.Add(vRoots);
            enterRedFocus.Body.Variables.Add(vLc);

            var eril = enterRedFocus.Body.GetILProcessor();
            var eRet = eril.Create(OpCodes.Ret);
            var eFindMain = eril.Create(OpCodes.Ldstr, "MainRoom");
            var eCheckLc = eril.Create(OpCodes.Ldloc, vContents);
            var eCheckIntro = eril.Create(OpCodes.Ldstr, "_REDEEMER_STUFF/CUTSCENE_RedeemerIntro");

            // if (IsHighTier() || _redeemerFocusActive) return;
            eril.Emit(OpCodes.Call, isHigh);
            eril.Emit(OpCodes.Brtrue, eRet);
            eril.Emit(OpCodes.Ldsfld, redFocusActiveField);
            eril.Emit(OpCodes.Brtrue, eRet);

            // _redeemerPaused = new GameObject[256]; _redeemerPausedCount = 0; _redeemerFocusActive = true;
            eril.Emit(OpCodes.Ldc_I4, 256);
            eril.Emit(OpCodes.Newarr, goRef);
            eril.Emit(OpCodes.Stsfld, redPausedField);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Stsfld, redPausedCountField);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Stsfld, redFocusActiveField);

            // 1) Pause all active root R_* rooms (~8,140 GOs, 0 cross-refs from _REDEEMER_STUFF)
            eril.Emit(OpCodes.Call, getActiveSceneRef);
            eril.Emit(OpCodes.Stloc, vScene);
            eril.Emit(OpCodes.Ldloca, vScene);
            eril.Emit(OpCodes.Call, sceneGetRootsRef);
            eril.Emit(OpCodes.Stloc, vRoots);
            eril.Emit(OpCodes.Ldloc, vRoots);
            eril.Emit(OpCodes.Brfalse, eFindMain);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Stloc, vIdx);
            var rCond = eril.Create(OpCodes.Ldloc, vIdx);
            var rNext = eril.Create(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Br, rCond);
            var rBody = eril.Create(OpCodes.Ldloc, vRoots);
            eril.Append(rBody);
            eril.Emit(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Ldelem_Ref);
            eril.Emit(OpCodes.Stloc, vChild);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, rNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, goGetActiveSelfRef);
            eril.Emit(OpCodes.Brfalse, rNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, objGetNameRef);
            eril.Emit(OpCodes.Stloc, vName);
            eril.Emit(OpCodes.Ldloc, vName);
            eril.Emit(OpCodes.Brfalse, rNext);
            eril.Emit(OpCodes.Ldloc, vName);
            eril.Emit(OpCodes.Ldstr, "R_");
            eril.Emit(OpCodes.Callvirt, strStartsWithRef);
            eril.Emit(OpCodes.Brfalse, rNext);
            eril.Emit(OpCodes.Ldsfld, redPausedCountField);
            eril.Emit(OpCodes.Stloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4, 256);
            eril.Emit(OpCodes.Bge, rNext);
            eril.Emit(OpCodes.Ldsfld, redPausedField);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Stelem_Ref);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stsfld, redPausedCountField);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Callvirt, goSetActiveRef);
            eril.Append(rNext);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stloc, vIdx);
            eril.Append(rCond);
            eril.Emit(OpCodes.Ldloc, vRoots);
            eril.Emit(OpCodes.Ldlen);
            eril.Emit(OpCodes.Conv_I4);
            eril.Emit(OpCodes.Blt, rBody);

            // 2) MainRoom/_CONTENTS: pause every active child NOT in the balcony whitelist (~12,000 GOs)
            eril.Append(eFindMain);
            eril.Emit(OpCodes.Call, goFindRef);
            eril.Emit(OpCodes.Stloc, vMain);
            eril.Emit(OpCodes.Ldloc, vMain);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, eCheckIntro);

            eril.Emit(OpCodes.Ldloc, vMain);
            eril.Emit(OpCodes.Callvirt, getTransformRef);
            eril.Emit(OpCodes.Ldstr, "_CONTENTS");
            eril.Emit(OpCodes.Callvirt, transFindRef);
            eril.Emit(OpCodes.Stloc, vContents);
            eril.Emit(OpCodes.Ldloc, vContents);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, eCheckIntro);

            eril.Emit(OpCodes.Ldloc, vContents);
            eril.Emit(OpCodes.Callvirt, transGetChildCountRef);
            eril.Emit(OpCodes.Stloc, vChildCount);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Stloc, vIdx);
            var eLoopCond = eril.Create(OpCodes.Ldloc, vIdx);
            var eLoopNext = eril.Create(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Br, eLoopCond);

            var eLoopBody = eril.Create(OpCodes.Ldloc, vContents);
            eril.Append(eLoopBody);
            eril.Emit(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Callvirt, transGetChildRef);
            eril.Emit(OpCodes.Callvirt, getGoRef);
            eril.Emit(OpCodes.Stloc, vChild);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, eLoopNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, goGetActiveSelfRef);
            eril.Emit(OpCodes.Brfalse, eLoopNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, objGetNameRef);
            eril.Emit(OpCodes.Stloc, vName);
            eril.Emit(OpCodes.Ldloc, vName);
            eril.Emit(OpCodes.Brfalse, eLoopNext);

            foreach (string keep in new[]
            {
                "LevelChunks", "Probuilder", "BG", "LIGHT_MAIN", "Light_Main_WithCookie",
                "AlwaysOnForCutscene", "SafetyCollider", "floor (1)",
                "Collider_CanyonEdge1", "Collider_CanyonEdge2", "Collider_CanyonEdge3", "RockEdgeCollider",
            })
            {
                eril.Emit(OpCodes.Ldloc, vName);
                eril.Emit(OpCodes.Ldstr, keep);
                eril.Emit(OpCodes.Call, strEqRef);
                eril.Emit(OpCodes.Brtrue, eLoopNext);
            }

            eril.Emit(OpCodes.Ldsfld, redPausedCountField);
            eril.Emit(OpCodes.Stloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4, 256);
            eril.Emit(OpCodes.Bge, eLoopNext);
            eril.Emit(OpCodes.Ldsfld, redPausedField);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Stelem_Ref);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stsfld, redPausedCountField);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Callvirt, goSetActiveRef);

            eril.Append(eLoopNext);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stloc, vIdx);
            eril.Append(eLoopCond);
            eril.Emit(OpCodes.Ldloc, vChildCount);
            eril.Emit(OpCodes.Blt, eLoopBody);

            // 3) MainRoom/_CONTENTS/LevelChunks: keep ONLY chunks 13, 14, 19, 20 (~21,000 GOs paused)
            eril.Append(eCheckLc);
            eril.Emit(OpCodes.Ldstr, "LevelChunks");
            eril.Emit(OpCodes.Callvirt, transFindRef);
            eril.Emit(OpCodes.Stloc, vLc);
            eril.Emit(OpCodes.Ldloc, vLc);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, eCheckIntro);

            eril.Emit(OpCodes.Ldloc, vLc);
            eril.Emit(OpCodes.Callvirt, transGetChildCountRef);
            eril.Emit(OpCodes.Stloc, vChildCount);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Stloc, vIdx);
            var lcCond = eril.Create(OpCodes.Ldloc, vIdx);
            var lcNext = eril.Create(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Br, lcCond);

            var lcBody = eril.Create(OpCodes.Ldloc, vLc);
            eril.Append(lcBody);
            eril.Emit(OpCodes.Ldloc, vIdx);
            eril.Emit(OpCodes.Callvirt, transGetChildRef);
            eril.Emit(OpCodes.Callvirt, getGoRef);
            eril.Emit(OpCodes.Stloc, vChild);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, lcNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, goGetActiveSelfRef);
            eril.Emit(OpCodes.Brfalse, lcNext);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Callvirt, objGetNameRef);
            eril.Emit(OpCodes.Stloc, vName);
            eril.Emit(OpCodes.Ldloc, vName);
            eril.Emit(OpCodes.Brfalse, lcNext);

            foreach (string keepChunk in new[] { "13", "14", "19", "20" })
            {
                eril.Emit(OpCodes.Ldloc, vName);
                eril.Emit(OpCodes.Ldstr, keepChunk);
                eril.Emit(OpCodes.Call, strEqRef);
                eril.Emit(OpCodes.Brtrue, lcNext);
            }

            eril.Emit(OpCodes.Ldsfld, redPausedCountField);
            eril.Emit(OpCodes.Stloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4, 256);
            eril.Emit(OpCodes.Bge, lcNext);
            eril.Emit(OpCodes.Ldsfld, redPausedField);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Stelem_Ref);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stsfld, redPausedCountField);
            eril.Emit(OpCodes.Ldloc, vChild);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Callvirt, goSetActiveRef);

            eril.Append(lcNext);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stloc, vIdx);
            eril.Append(lcCond);
            eril.Emit(OpCodes.Ldloc, vChildCount);
            eril.Emit(OpCodes.Blt, lcBody);

            // 4) Pause CUTSCENE_RedeemerIntro too if active
            eril.Append(eCheckIntro);
            eril.Emit(OpCodes.Call, goFindRef);
            eril.Emit(OpCodes.Stloc, vIntro);
            eril.Emit(OpCodes.Ldloc, vIntro);
            eril.Emit(OpCodes.Ldnull);
            eril.Emit(OpCodes.Call, objEqRef);
            eril.Emit(OpCodes.Brtrue, eRet);
            eril.Emit(OpCodes.Ldloc, vIntro);
            eril.Emit(OpCodes.Callvirt, goGetActiveSelfRef);
            eril.Emit(OpCodes.Brfalse, eRet);
            eril.Emit(OpCodes.Ldsfld, redPausedCountField);
            eril.Emit(OpCodes.Stloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4, 256);
            eril.Emit(OpCodes.Bge, eRet);
            eril.Emit(OpCodes.Ldsfld, redPausedField);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldloc, vIntro);
            eril.Emit(OpCodes.Stelem_Ref);
            eril.Emit(OpCodes.Ldloc, vCnt);
            eril.Emit(OpCodes.Ldc_I4_1);
            eril.Emit(OpCodes.Add);
            eril.Emit(OpCodes.Stsfld, redPausedCountField);
            eril.Emit(OpCodes.Ldloc, vIntro);
            eril.Emit(OpCodes.Ldc_I4_0);
            eril.Emit(OpCodes.Callvirt, goSetActiveRef);
            eril.Append(eRet);

            // Fix GameObject.get_transform reference (not Component.get_transform!)
            var goGetTransformRef = mod.ImportReference(goDef.Methods.First(m => m.Name == "get_transform" && m.Parameters.Count == 0));
            foreach (var ins in enterRedFocus.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Callvirt && ins.Operand == getTransformRef)
                    ins.Operand = goGetTransformRef;
            }
            WidenShortBranches(enterRedFocus.Body);
        }
        rtType.Methods.Add(enterRedFocus);

        var exitRedFocus = new MethodDefinition(
            "ExitRedeemerFocus",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        exitRedFocus.Body.InitLocals = true;
        {
            var xIdx = new VariableDefinition(mod.TypeSystem.Int32);
            var xGo = new VariableDefinition(goRef);
            exitRedFocus.Body.Variables.Add(xIdx);
            exitRedFocus.Body.Variables.Add(xGo);
            var xril = exitRedFocus.Body.GetILProcessor();
            var xRet = xril.Create(OpCodes.Ret);
            var xCond = xril.Create(OpCodes.Ldloc, xIdx);
            var xNext = xril.Create(OpCodes.Ldloc, xIdx);
            var xDoneLoop = xril.Create(OpCodes.Ldc_I4_0);

            xril.Emit(OpCodes.Ldsfld, redFocusActiveField);
            xril.Emit(OpCodes.Brfalse, xRet);
            xril.Emit(OpCodes.Ldc_I4_0);
            xril.Emit(OpCodes.Stsfld, redFocusActiveField);
            xril.Emit(OpCodes.Ldsfld, redPausedField);
            xril.Emit(OpCodes.Brfalse, xDoneLoop);
            xril.Emit(OpCodes.Ldc_I4_0);
            xril.Emit(OpCodes.Stloc, xIdx);
            xril.Emit(OpCodes.Br, xCond);

            var xBody = xril.Create(OpCodes.Ldsfld, redPausedField);
            xril.Append(xBody);
            xril.Emit(OpCodes.Ldloc, xIdx);
            xril.Emit(OpCodes.Ldelem_Ref);
            xril.Emit(OpCodes.Stloc, xGo);
            xril.Emit(OpCodes.Ldloc, xGo);
            xril.Emit(OpCodes.Ldnull);
            xril.Emit(OpCodes.Call, objNeqRef);
            var xClearSlot = xril.Create(OpCodes.Ldsfld, redPausedField);
            xril.Emit(OpCodes.Brfalse, xClearSlot);
            xril.Emit(OpCodes.Ldloc, xGo);
            xril.Emit(OpCodes.Ldc_I4_1);
            xril.Emit(OpCodes.Callvirt, goSetActiveRef);
            xril.Append(xClearSlot);
            xril.Emit(OpCodes.Ldloc, xIdx);
            xril.Emit(OpCodes.Ldnull);
            xril.Emit(OpCodes.Stelem_Ref);

            xril.Append(xNext);
            xril.Emit(OpCodes.Ldc_I4_1);
            xril.Emit(OpCodes.Add);
            xril.Emit(OpCodes.Stloc, xIdx);
            xril.Append(xCond);
            xril.Emit(OpCodes.Ldsfld, redPausedCountField);
            xril.Emit(OpCodes.Blt, xBody);

            xril.Append(xDoneLoop);
            xril.Emit(OpCodes.Stsfld, redPausedCountField);
            xril.Append(xRet);
            WidenShortBranches(exitRedFocus.Body);
        }
        rtType.Methods.Add(exitRedFocus);

        mod.Types.Add(rtType);
        Console.WriteLine("[DeathsDoorPatcher] Injected DDPortRuntime.{IsHighTier,ApplyTier,OptimizeSceneCamerasAndNpcs,RefreshLocalizedTexts,ReleaseVisualMeshCpuCopies,UnloadUnusedCjkAtlases,OnSceneSettled,ClearRedeemerFocusState,EnterRedeemerFocus,ExitRedeemerFocus}");
        return (apply, settled, optScene);
    }

    /// <summary>
    /// 3) Unity.Postprocessing.Runtime.dll Mali optimizations:
    ///    - RuntimeUtilities.defaultHDRRenderTextureFormat -> RGB111110Float (22)
    ///    - PostProcessLayer.InitLegacy() -> m_Camera.allowMSAA = false
    ///    - Dithering.Render() -> pin blueNoise64 index to 0
    ///    - BloomRenderer.Render() -> force settings.fastMode.value = true (4-tap BLOOM_LOW)
    /// </summary>
    private static void PatchPostProcessing(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "Unity.Postprocessing.Runtime.dll");
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[DeathsDoorPatcher] Skipping PostProcessing patch (missing {dllPath})");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        bool modified = false;

        // 3a. RuntimeUtilities.get_defaultHDRRenderTextureFormat -> 22 (RGB111110Float)
        var ruType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.RuntimeUtilities");
        var getHdr = ruType?.Methods.FirstOrDefault(m => m.Name == "get_defaultHDRRenderTextureFormat" && m.HasBody);
        if (getHdr != null)
        {
            getHdr.Body.Variables.Clear();
            getHdr.Body.ExceptionHandlers.Clear();
            var il = getHdr.Body.GetILProcessor();
            il.Clear();
            il.Emit(OpCodes.Ldc_I4_S, (sbyte)22); // RenderTextureFormat.RGB111110Float
            il.Emit(OpCodes.Ret);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Patched RuntimeUtilities.defaultHDRRenderTextureFormat -> RGB111110Float (22)");
        }

        // 3b. PostProcessLayer.InitLegacy(): m_Camera.allowMSAA = false
        var pplType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        var initLegacy = pplType?.Methods.FirstOrDefault(m => m.Name == "InitLegacy" && m.HasBody);
        var camField = pplType?.Fields.FirstOrDefault(f => f.Name == "m_Camera");
        if (initLegacy != null && camField != null && File.Exists(corePath))
        {
            if (!initLegacy.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "set_allowMSAA"))
            {
                using var coreAsm = ReadAssembly(corePath, managedDir);
                var setMsaaDef = coreAsm.MainModule.GetType("UnityEngine.Camera")?
                    .Methods.FirstOrDefault(m => m.Name == "set_allowMSAA" && m.Parameters.Count == 1);
                if (setMsaaDef != null)
                {
                    var il = initLegacy.Body.GetILProcessor();
                    var retIns = initLegacy.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldfld, camField));
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(setMsaaDef)));
                    modified = true;
                    Console.WriteLine("[DeathsDoorPatcher] Patched PostProcessLayer.InitLegacy() -> m_Camera.allowMSAA = false");
                }
            }
        }

        // 3b2. PostProcessLayer.SetLegacyCameraFlags(): replace `camera.depthTextureMode |= depthTextureMode`
        // with `camera.depthTextureMode = depthTextureMode` so non-fog/non-DoF scenes skip _CameraDepthTexture!
        var setLegacyFlags = pplType?.Methods.FirstOrDefault(m => m.Name == "SetLegacyCameraFlags" && m.HasBody);
        if (setLegacyFlags != null)
        {
            var instrs = setLegacyFlags.Body.Instructions;
            var il = setLegacyFlags.Body.GetILProcessor();
            int cleared = 0;
            for (int i = 0; i + 3 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Callvirt &&
                    instrs[i].Operand is MethodReference mrGet && mrGet.Name == "get_depthTextureMode" &&
                    (instrs[i + 1].OpCode == OpCodes.Ldloc_0 || instrs[i + 1].OpCode == OpCodes.Ldloc_S) &&
                    instrs[i + 2].OpCode == OpCodes.Or &&
                    instrs[i + 3].OpCode == OpCodes.Callvirt &&
                    instrs[i + 3].Operand is MethodReference mrSet && mrSet.Name == "set_depthTextureMode")
                {
                    // Stack before i: [camera, camera]. Remove Dup (i-1), get_depthTextureMode (i), Or (i+2).
                    if (i > 0 && instrs[i - 1].OpCode == OpCodes.Dup)
                    {
                        il.Remove(instrs[i + 2]);
                        il.Remove(instrs[i]);
                        il.Remove(instrs[i - 1]);
                    }
                    else
                    {
                        // Fallback: just replace get_depthTextureMode with Pop; nop-or handled? Actually safer: swap Dup+get+or
                        instrs[i].OpCode = OpCodes.Pop;
                        instrs[i].Operand = null;
                        instrs[i + 2].OpCode = OpCodes.Nop;
                    }
                    cleared++;
                    modified = true;
                    break;
                }
            }
            WidenShortBranches(setLegacyFlags.Body);
            Console.WriteLine($"[DeathsDoorPatcher] Patched PostProcessLayer.SetLegacyCameraFlags() -> direct depthTextureMode assign ({cleared} site(s))");
        }

        // 3c. Dithering.Render(): pin m_NoiseTextureIndex to 0
        var dithType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.Dithering");
        var dithRender = dithType?.Methods.FirstOrDefault(m => m.Name == "Render" && m.HasBody);
        if (dithRender != null)
        {
            int pinned = 0;
            foreach (var ins in dithRender.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4_1)
                {
                    ins.OpCode = OpCodes.Ldc_I4_0;
                    pinned++;
                    modified = true;
                }
            }
            if (pinned > 0)
                Console.WriteLine("[DeathsDoorPatcher] Pinned Dithering blue-noise index to 0");
        }

        // 3d/3e. Cached static helper DDPostProcessCache so Bloom/Grain never call Environment.GetEnvironmentVariable per frame!
        var bloomType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.Bloom");
        using var ppMscorlib = ReadAssembly(Path.Combine(managedDir, "mscorlib.dll"), managedDir);
        var envGet = asm.MainModule.ImportReference(
            ppMscorlib.MainModule.GetType("System.Environment").Methods
                .First(m => m.Name == "GetEnvironmentVariable" && m.Parameters.Count == 1));
        var strEq = asm.MainModule.ImportReference(
            ppMscorlib.MainModule.GetType("System.String").Methods
                .First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));

        var existingPpCache = asm.MainModule.GetType("DDPostProcessCache");
        if (existingPpCache != null) asm.MainModule.Types.Remove(existingPpCache);
        var ppCacheType = new TypeDefinition(
            "", "DDPostProcessCache",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            asm.MainModule.TypeSystem.Object);
        var bloomCacheF = new FieldDefinition("_bloom", FieldAttributes.Private | FieldAttributes.Static, asm.MainModule.TypeSystem.Int32);
        var grainCacheF = new FieldDefinition("_grain", FieldAttributes.Private | FieldAttributes.Static, asm.MainModule.TypeSystem.Int32);
        var lastVolLayerF = new FieldDefinition("_lastVolLayer", FieldAttributes.Assembly | FieldAttributes.Static, pplType);
        ppCacheType.Fields.Add(bloomCacheF);
        ppCacheType.Fields.Add(grainCacheF);
        ppCacheType.Fields.Add(lastVolLayerF);

        var allowBloomM = new MethodDefinition("AllowBloom", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, asm.MainModule.TypeSystem.Boolean);
        {
            var cil = allowBloomM.Body.GetILProcessor();
            var lblCached = cil.Create(OpCodes.Ldsfld, bloomCacheF);
            var lblYes = cil.Create(OpCodes.Ldc_I4_2);
            var lblNo = cil.Create(OpCodes.Ldc_I4_1);
            var lblStore = cil.Create(OpCodes.Stsfld, bloomCacheF);
            cil.Emit(OpCodes.Ldsfld, bloomCacheF);
            cil.Emit(OpCodes.Brtrue, lblCached);
            cil.Emit(OpCodes.Ldstr, "DD_BLOOM");
            cil.Emit(OpCodes.Call, envGet);
            cil.Emit(OpCodes.Ldstr, "1");
            cil.Emit(OpCodes.Call, strEq);
            cil.Emit(OpCodes.Brtrue, lblYes);
            cil.Emit(OpCodes.Ldstr, "DD_BLOOM");
            cil.Emit(OpCodes.Call, envGet);
            cil.Emit(OpCodes.Ldstr, "0");
            cil.Emit(OpCodes.Call, strEq);
            cil.Emit(OpCodes.Brtrue, lblNo);
            cil.Emit(OpCodes.Ldstr, "DD_TIER");
            cil.Emit(OpCodes.Call, envGet);
            cil.Emit(OpCodes.Ldstr, "high");
            cil.Emit(OpCodes.Call, strEq);
            cil.Emit(OpCodes.Brtrue, lblYes);
            cil.Append(lblNo);
            cil.Emit(OpCodes.Br, lblStore);
            cil.Append(lblYes);
            cil.Append(lblStore);
            cil.Append(lblCached);
            cil.Emit(OpCodes.Ldc_I4_2);
            cil.Emit(OpCodes.Ceq);
            cil.Emit(OpCodes.Ret);
        }
        ppCacheType.Methods.Add(allowBloomM);

        var allowGrainM = new MethodDefinition("AllowGrain", MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, asm.MainModule.TypeSystem.Boolean);
        {
            var cil = allowGrainM.Body.GetILProcessor();
            var lblCached = cil.Create(OpCodes.Ldsfld, grainCacheF);
            var lblNo = cil.Create(OpCodes.Ldc_I4_1);
            var lblStore = cil.Create(OpCodes.Stsfld, grainCacheF);
            cil.Emit(OpCodes.Ldsfld, grainCacheF);
            cil.Emit(OpCodes.Brtrue, lblCached);
            cil.Emit(OpCodes.Ldstr, "DD_TIER");
            cil.Emit(OpCodes.Call, envGet);
            cil.Emit(OpCodes.Ldstr, "high");
            cil.Emit(OpCodes.Call, strEq);
            cil.Emit(OpCodes.Brfalse, lblNo);
            cil.Emit(OpCodes.Ldc_I4_2);
            cil.Emit(OpCodes.Br, lblStore);
            cil.Append(lblNo);
            cil.Append(lblStore);
            cil.Append(lblCached);
            cil.Emit(OpCodes.Ldc_I4_2);
            cil.Emit(OpCodes.Ceq);
            cil.Emit(OpCodes.Ret);
        }
        ppCacheType.Methods.Add(allowGrainM);
        asm.MainModule.Types.Add(ppCacheType);

        var bloomEnabled = bloomType?.Methods.FirstOrDefault(m => m.Name == "IsEnabledAndSupported" && m.HasBody && m.Parameters.Count == 1);
        if (bloomEnabled != null)
        {
            var il = bloomEnabled.Body.GetILProcessor();
            WidenShortBranches(bloomEnabled.Body);
            var first = bloomEnabled.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, allowBloomM));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            WidenShortBranches(bloomEnabled.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Patched Bloom.IsEnabledAndSupported() -> cached DD_TIER/DD_BLOOM check");
        }

        // 3e. Grain.IsEnabledAndSupported(): disable Grain on DD_TIER=low/med (cached, saves 128x128 FBO pass + getenv)
        var grainType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.Grain");
        var grainEnabled = grainType?.Methods.FirstOrDefault(m => m.Name == "IsEnabledAndSupported" && m.HasBody && m.Parameters.Count == 1);
        if (grainEnabled != null)
        {
            var il = grainEnabled.Body.GetILProcessor();
            WidenShortBranches(grainEnabled.Body);
            var first = grainEnabled.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, allowGrainM));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            WidenShortBranches(grainEnabled.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Patched Grain.IsEnabledAndSupported() -> cached non-high disable");
        }

        // 3f. BloomRenderer.Render(): force fastMode = true and cap diffusion on med tier (cuts pyramid FBO switches)
        var fastModeField = bloomType?.Fields.FirstOrDefault(f => f.Name == "fastMode");
        var diffField = bloomType?.Fields.FirstOrDefault(f => f.Name == "diffusion");
        var brType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.BloomRenderer");
        var brRender = brType?.Methods.FirstOrDefault(m => m.Name == "Render" && m.HasBody && m.Parameters.Count == 1);
        var baseSettingsMethod = brType?.BaseType?.Resolve()?.Methods.FirstOrDefault(m => m.Name == "get_settings" && m.Parameters.Count == 0);
        if (bloomType != null && fastModeField != null && brRender != null && baseSettingsMethod != null)
        {
            var boolParamType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.BoolParameter");
            var valFieldDef = boolParamType?.BaseType?.Resolve()?.Fields.FirstOrDefault(f => f.Name == "value");
            if (valFieldDef != null)
            {
                var baseGen = (GenericInstanceType)brType.BaseType;
                var getSettingsRef = new MethodReference(baseSettingsMethod.Name, baseSettingsMethod.ReturnType, baseGen)
                {
                    HasThis = true,
                    ExplicitThis = false,
                    CallingConvention = baseSettingsMethod.CallingConvention,
                };
                var paramGen = (GenericInstanceType)boolParamType.BaseType;
                var valFieldRef = new FieldReference(valFieldDef.Name, valFieldDef.FieldType, paramGen);

                var il = brRender.Body.GetILProcessor();
                var first = brRender.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(getSettingsRef)));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fastModeField));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(first, il.Create(OpCodes.Stfld, asm.MainModule.ImportReference(valFieldRef)));

                // Cap diffusion to <= 3.0f across all tiers (1 pyramid pass = +1 FBO switch instead of +11)
                var floatParamType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.FloatParameter");
                var fValFieldDef = floatParamType?.BaseType?.Resolve()?.Fields.FirstOrDefault(f => f.Name == "value");
                if (diffField != null && fValFieldDef != null)
                {
                    var fParamGen = (GenericInstanceType)floatParamType.BaseType;
                    var fValFieldRef = new FieldReference(fValFieldDef.Name, fValFieldDef.FieldType, fParamGen);
                    WidenShortBranches(brRender.Body);
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(getSettingsRef)));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, diffField));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, asm.MainModule.ImportReference(fValFieldRef)));
                    il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 3.0f));
                    il.InsertBefore(first, il.Create(OpCodes.Ble_Un, first));
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(getSettingsRef)));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, diffField));
                    il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 3.0f));
                    il.InsertBefore(first, il.Create(OpCodes.Stfld, asm.MainModule.ImportReference(fValFieldRef)));
                    WidenShortBranches(brRender.Body);
                }

                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Forced BloomRenderer.Render() -> fastMode = true (+ diffusion cap <= 3.0 on all tiers)");
            }
        }

        // 3g. ColorGradingRenderer.RenderHDRPipeline2D(): throttle LUT re-bake + GetCurveTexture().Apply() to every 8th frame
        var cgType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.ColorGradingRenderer");
        var cgRender = cgType?.Methods.FirstOrDefault(m => m.Name == "RenderHDRPipeline2D" && m.HasBody && m.Parameters.Count == 1);
        var cgLutField = cgType?.Fields.FirstOrDefault(f => f.Name == "m_InternalLdrLut");
        if (cgRender != null && cgLutField != null && File.Exists(corePath))
        {
            using var cgCore = ReadAssembly(corePath, managedDir);
            var cgTimeDef = cgCore.MainModule.GetType("UnityEngine.Time")?.Methods.FirstOrDefault(m => m.Name == "get_frameCount" && m.Parameters.Count == 0);
            var cgObjNeqDef = cgCore.MainModule.GetType("UnityEngine.Object")?.Methods.FirstOrDefault(m => m.Name == "op_Inequality" && m.Parameters.Count == 2);
            var cgIsCreatedDef = cgCore.MainModule.GetType("UnityEngine.RenderTexture")?.Methods.FirstOrDefault(m => m.Name == "IsCreated" && m.Parameters.Count == 0);
            Instruction bindTarget = null;
            var instrs = cgRender.Body.Instructions;
            for (int i = 1; i + 1 < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Callvirt &&
                    instrs[i].Operand is MethodReference mr && mr.Name == "EndSample" &&
                    instrs[i - 1].OpCode == OpCodes.Ldstr && instrs[i - 1].Operand as string == "HdrColorGradingLut2D")
                {
                    bindTarget = instrs[i + 1];
                    break;
                }
            }
            if (bindTarget != null && cgTimeDef != null && cgObjNeqDef != null && cgIsCreatedDef != null)
            {
                WidenShortBranches(cgRender.Body);
                var il = cgRender.Body.GetILProcessor();
                var first = instrs[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, cgLutField));
                il.InsertBefore(first, il.Create(OpCodes.Ldnull));
                il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(cgObjNeqDef)));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, cgLutField));
                il.InsertBefore(first, il.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(cgIsCreatedDef)));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(cgTimeDef)));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4, 31));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, bindTarget));
                WidenShortBranches(cgRender.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled ColorGradingRenderer.RenderHDRPipeline2D() LUT bake to every 32nd frame");
            }
        }

        // 3h. PostProcessManager.UpdateSettings(): throttle volume blending 4x on low/med tier while
        // always running immediately whenever a new PostProcessLayer (scene/camera) appears.
        var ppmType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.PostProcessManager");
        var ppmUpd = ppmType?.Methods.FirstOrDefault(m => m.Name == "UpdateSettings" && m.HasBody && m.Parameters.Count == 2);
        if (ppmUpd != null && File.Exists(corePath))
        {
            using var pmCore = ReadAssembly(corePath, managedDir);
            var pmTimeDef = pmCore.MainModule.GetType("UnityEngine.Time")?.Methods.FirstOrDefault(m => m.Name == "get_frameCount" && m.Parameters.Count == 0);
            if (pmTimeDef != null)
            {
                WidenShortBranches(ppmUpd.Body);
                var il = ppmUpd.Body.GetILProcessor();
                var first = ppmUpd.Body.Instructions[0];
                var lblUpdate = il.Create(OpCodes.Ldarg_1);
                // if (!AllowGrain() && _lastVolLayer == postProcessLayer && (Time.frameCount & 3) != 0) return;
                // _lastVolLayer = postProcessLayer;
                il.InsertBefore(first, il.Create(OpCodes.Call, allowGrainM));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldsfld, lastVolLayerF));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_1));
                il.InsertBefore(first, il.Create(OpCodes.Bne_Un, lblUpdate));
                il.InsertBefore(first, il.Create(OpCodes.Call, asm.MainModule.ImportReference(pmTimeDef)));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblUpdate));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                il.InsertBefore(first, lblUpdate);
                il.InsertBefore(first, il.Create(OpCodes.Stsfld, lastVolLayerF));
                WidenShortBranches(ppmUpd.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled PostProcessManager.UpdateSettings() 4x on low/med tier");
            }
        }

        if (modified)
            SaveAssembly(asm, dllPath);
    }

    /// <summary>
    /// 4) InControl.dll Windows-compiled -> Android ARM64 fixes:
    ///    - Utility.GetPlatformName(bool): GetWindowsVersion() -> SystemInfo.operatingSystem
    ///    - XboxOneBluetoothAndroidUnityProfile.Define(): LT Analog(12)->Analog(6), RT Analog(11)->Analog(7)
    ///    - UnityKeyboardProvider: GetKeyIsPressed/AnyKeyIsPressed -> false
    /// </summary>
    private static void PatchInControl(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "InControl.dll");
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        if (!File.Exists(dllPath) || !File.Exists(corePath))
        {
            Console.WriteLine($"[DeathsDoorPatcher] Skipping InControl patch (missing dll in {managedDir})");
            return;
        }

        using var coreAsm = ReadAssembly(corePath, managedDir);
        var getOsDef = coreAsm.MainModule.GetType("UnityEngine.SystemInfo")?
            .Methods.FirstOrDefault(m => m.Name == "get_operatingSystem" && m.Parameters.Count == 0);
        if (getOsDef == null)
        {
            Console.Error.WriteLine("[DeathsDoorPatcher] Warning: SystemInfo.get_operatingSystem not found");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        bool modified = false;

        var getPlat = asm.MainModule.GetType("InControl.Utility")?
            .Methods.FirstOrDefault(m => m.Name == "GetPlatformName" && m.HasBody && m.Parameters.Count == 1);
        if (getPlat != null)
        {
            var getOsRef = asm.MainModule.ImportReference(getOsDef);
            int calls = 0;
            foreach (var ins in getPlat.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr && mr.Name == "GetWindowsVersion")
                {
                    ins.Operand = getOsRef;
                    calls++;
                    modified = true;
                }
            }
            Console.WriteLine($"[DeathsDoorPatcher] Patched InControl.Utility.GetPlatformName() ({calls} site(s))");
        }

        var xbDefine = asm.MainModule.GetType("InControl.UnityDeviceProfiles.XboxOneBluetoothAndroidUnityProfile")?
            .Methods.FirstOrDefault(m => m.Name == "Define" && m.HasBody);
        if (xbDefine != null)
        {
            var instrs = xbDefine.Body.Instructions;
            int trigPatched = 0;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand is string label &&
                    (label == "Left Trigger" || label == "Right Trigger"))
                {
                    int wantAxis = label == "Left Trigger" ? 6 : 7;
                    for (int j = i + 1; j < Math.Min(i + 12, instrs.Count - 1); j++)
                    {
                        if (instrs[j + 1].OpCode == OpCodes.Call &&
                            instrs[j + 1].Operand is MethodReference mr &&
                            mr.Name == "Analog")
                        {
                            int curAxis = GetLdcI4Value(instrs[j]);
                            if (curAxis >= 0 && curAxis != wantAxis)
                            {
                                SetLdcI4Value(instrs[j], wantAxis);
                                trigPatched++;
                                modified = true;
                            }
                            break;
                        }
                    }
                }
            }
            Console.WriteLine($"[DeathsDoorPatcher] Patched XboxOneBluetoothAndroidUnityProfile triggers ({trigPatched} axes -> Analog 6/7)");
        }

        var kbType = asm.MainModule.GetType("InControl.UnityKeyboardProvider");
        if (kbType != null)
        {
            int kbPatched = 0;
            foreach (string mname in new[] { "GetKeyIsPressed", "AnyKeyIsPressed" })
            {
                var km = kbType.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (km == null) continue;
                MakeBoolReturnFalse(km);
                kbPatched++;
                modified = true;
            }
            Console.WriteLine($"[DeathsDoorPatcher] Disabled InControl.UnityKeyboardProvider ({kbPatched} methods -> false)");
        }

        if (modified)
            SaveAssembly(asm, dllPath);
    }

    private static int GetLdcI4Value(Instruction ins)
    {
        if (ins.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (ins.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (ins.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (ins.OpCode == OpCodes.Ldc_I4_3) return 3;
        if (ins.OpCode == OpCodes.Ldc_I4_4) return 4;
        if (ins.OpCode == OpCodes.Ldc_I4_5) return 5;
        if (ins.OpCode == OpCodes.Ldc_I4_6) return 6;
        if (ins.OpCode == OpCodes.Ldc_I4_7) return 7;
        if (ins.OpCode == OpCodes.Ldc_I4_8) return 8;
        if (ins.OpCode == OpCodes.Ldc_I4_S && ins.Operand is sbyte sb) return sb;
        if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int iv) return iv;
        return -1;
    }

    private static void SetLdcI4Value(Instruction ins, int val)
    {
        ins.Operand = null;
        switch (val)
        {
            case 6: ins.OpCode = OpCodes.Ldc_I4_6; break;
            case 7: ins.OpCode = OpCodes.Ldc_I4_7; break;
            default: ins.OpCode = OpCodes.Ldc_I4_S; ins.Operand = (sbyte)val; break;
        }
    }

    private static bool PatchFogRendererDepthFlag(ModuleDefinition mod, AssemblyDefinition coreAsm)
    {
        var fogRenderer = mod.GetType("FogRenderer");
        if (fogRenderer == null) return false;
        if (fogRenderer.Methods.Any(m => m.Name == "GetCameraFlags")) return false;
        var dtmType = coreAsm.MainModule.GetType("UnityEngine.DepthTextureMode");
        if (dtmType == null) return false;
        var m = new MethodDefinition(
            "GetCameraFlags",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            mod.ImportReference(dtmType));
        var il = m.Body.GetILProcessor();
        il.Emit(OpCodes.Ldc_I4_1); // DepthTextureMode.Depth
        il.Emit(OpCodes.Ret);
        fogRenderer.Methods.Add(m);
        Console.WriteLine("[DeathsDoorPatcher] Injected FogRenderer.GetCameraFlags() -> DepthTextureMode.Depth");
        return true;
    }

    private static bool PatchSwitchAndLowEndOptimizations(ModuleDefinition mod, AssemblyDefinition coreAsm, string managedDir)
    {
        using var mscorlibAsm = ReadAssembly(Path.Combine(managedDir, "mscorlib.dll"), managedDir);
        var envDef = mscorlibAsm.MainModule.GetType("System.Environment");
        var getEnvRef = mod.ImportReference(envDef.Methods.First(m => m.Name == "GetEnvironmentVariable" && m.Parameters.Count == 1));
        var strDef = mscorlibAsm.MainModule.GetType("System.String");
        var strEqRef = mod.ImportReference(strDef.Methods.First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));

        var compDef = coreAsm.MainModule.GetType("UnityEngine.Component");
        var getGoRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "get_gameObject" && m.Parameters.Count == 0));
        var getCompStrRef = mod.ImportReference(compDef.Methods.First(m =>
            m.Name == "GetComponent" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.String"));
        var goSetActiveRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.GameObject")
            .Methods.First(m => m.Name == "SetActive" && m.Parameters.Count == 1));
        var behDef = coreAsm.MainModule.GetType("UnityEngine.Behaviour");
        var behRef = mod.ImportReference(behDef);
        var behSetEnabledRef = mod.ImportReference(behDef.Methods.First(m => m.Name == "set_enabled" && m.Parameters.Count == 1));
        var objNeqRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Object")
            .Methods.First(m => m.Name == "op_Inequality" && m.Parameters.Count == 2));
        var isHighRef = mod.GetType("DDPortRuntime").Methods.First(m => m.Name == "IsHighTier");

        bool modified = false;

        // HardwareDisabler.OnEnable()
        var hd = mod.GetType("HardwareDisabler");
        var hdOnEnable = hd?.Methods.FirstOrDefault(m => m.Name == "OnEnable" && m.HasBody);
        if (hd != null && hdOnEnable != null)
        {
            var fDis = hd.Fields.First(f => f.Name == "disableOnSwitch");
            var fDisAnim = hd.Fields.First(f => f.Name == "disableAnimOnSwitch");
            var fDisWind = hd.Fields.First(f => f.Name == "disableWindOnSwitch");
            var fDisOnly = hd.Fields.First(f => f.Name == "disableOnSwitchOnly");
            var fEnOnly = hd.Fields.First(f => f.Name == "enableOnSwitchOnly");

            hdOnEnable.Body.Variables.Clear();
            hdOnEnable.Body.ExceptionHandlers.Clear();
            hdOnEnable.Body.InitLocals = true;
            var vBeh = new VariableDefinition(behRef);
            hdOnEnable.Body.Variables.Add(vBeh);
            var il = hdOnEnable.Body.GetILProcessor();
            il.Clear();

            var lblSwitchMode = il.Create(OpCodes.Ldarg_0);
            var lblHighRet = il.Create(OpCodes.Ret);
            var lblCheckDisOnly = il.Create(OpCodes.Ldarg_0);
            var lblDisableGo = il.Create(OpCodes.Ldarg_0);
            var lblCheckAnim = il.Create(OpCodes.Ldarg_0);
            var lblCheckWind = il.Create(OpCodes.Ldarg_0);
            var lblRet = il.Create(OpCodes.Ret);

            // if (!IsHighTier() || DD_SWITCH_CULL == "1") goto lblSwitchMode
            il.Emit(OpCodes.Call, isHighRef);
            il.Emit(OpCodes.Brfalse, lblSwitchMode);
            il.Emit(OpCodes.Ldstr, "DD_SWITCH_CULL");
            il.Emit(OpCodes.Call, getEnvRef);
            il.Emit(OpCodes.Ldstr, "1");
            il.Emit(OpCodes.Call, strEqRef);
            il.Emit(OpCodes.Brtrue, lblSwitchMode);

            // High tier: if (enableOnSwitchOnly) gameObject.SetActive(false); return;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, fEnOnly);
            il.Emit(OpCodes.Brfalse, lblHighRet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, getGoRef);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, goSetActiveRef);
            il.Append(lblHighRet);

            // Low/Med tier (Switch mode):
            // if (disableOnSwitch || disableOnSwitchOnly) { gameObject.SetActive(false); return; }
            il.Append(lblSwitchMode);
            il.Emit(OpCodes.Ldfld, fDis);
            il.Emit(OpCodes.Brtrue, lblDisableGo);
            il.Append(lblCheckDisOnly);
            il.Emit(OpCodes.Ldfld, fDisOnly);
            il.Emit(OpCodes.Brfalse, lblCheckAnim);
            il.Append(lblDisableGo);
            il.Emit(OpCodes.Call, getGoRef);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, goSetActiveRef);
            il.Emit(OpCodes.Ret);

            // if (disableAnimOnSwitch) { var a = GetComponent("Animator") as Behaviour; if (a != null) a.enabled = false; }
            il.Append(lblCheckAnim);
            il.Emit(OpCodes.Ldfld, fDisAnim);
            il.Emit(OpCodes.Brfalse, lblCheckWind);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "Animator");
            il.Emit(OpCodes.Call, getCompStrRef);
            il.Emit(OpCodes.Isinst, behRef);
            il.Emit(OpCodes.Stloc, vBeh);
            il.Emit(OpCodes.Ldloc, vBeh);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, objNeqRef);
            il.Emit(OpCodes.Brfalse, lblCheckWind);
            il.Emit(OpCodes.Ldloc, vBeh);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, behSetEnabledRef);

            // if (disableWindOnSwitch) { var w = GetComponent("WindObject") as Behaviour; if (w != null) w.enabled = false; }
            il.Append(lblCheckWind);
            il.Emit(OpCodes.Ldfld, fDisWind);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "WindObject");
            il.Emit(OpCodes.Call, getCompStrRef);
            il.Emit(OpCodes.Isinst, behRef);
            il.Emit(OpCodes.Stloc, vBeh);
            il.Emit(OpCodes.Ldloc, vBeh);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Call, objNeqRef);
            il.Emit(OpCodes.Brfalse, lblRet);
            il.Emit(OpCodes.Ldloc, vBeh);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, behSetEnabledRef);
            il.Append(lblRet);
            WidenShortBranches(hdOnEnable.Body);
            Console.WriteLine("[DeathsDoorPatcher] Enabled HardwareDisabler Switch culling on low/med tiers (2,138 components)");
            modified = true;
        }

        // HardwareLight: isLowEndHardware(), isXbox(), Awake() cullLightOnSwitchSpecific
        var hl = mod.GetType("HardwareLight");
        if (hl != null)
        {
            foreach (string mname in new[] { "isLowEndHardware", "isXbox" })
            {
                var hm = hl.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (hm == null) continue;
                hm.Body.Variables.Clear();
                hm.Body.ExceptionHandlers.Clear();
                var il = hm.Body.GetILProcessor();
                il.Clear();
                var lblTrue = il.Create(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Call, isHighRef);
                il.Emit(OpCodes.Brfalse, lblTrue);
                il.Emit(OpCodes.Ldstr, "DD_SWITCH_CULL");
                il.Emit(OpCodes.Call, getEnvRef);
                il.Emit(OpCodes.Ldstr, "1");
                il.Emit(OpCodes.Call, strEqRef);
                il.Emit(OpCodes.Ret);
                il.Append(lblTrue);
                il.Emit(OpCodes.Ret);
                WidenShortBranches(hm.Body);
                modified = true;
            }
            var hlAwake = hl.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
            var fCullSw = hl.Fields.FirstOrDefault(f => f.Name == "cullLightOnSwitchSpecific");
            var mIsLow = hl.Methods.FirstOrDefault(m => m.Name == "isLowEndHardware");
            var mDisLight = hl.Methods.FirstOrDefault(m => m.Name == "disableLightSource");
            if (hlAwake != null && fCullSw != null && mIsLow != null && mDisLight != null)
            {
                WidenShortBranches(hlAwake.Body);
                var il = hlAwake.Body.GetILProcessor();
                var retIns = hlAwake.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                // Insert before `base.enabled = false; ret;`
                var anchor = retIns.Previous != null && retIns.Previous.OpCode == OpCodes.Call
                    ? retIns.Previous.Previous?.Previous ?? retIns
                    : retIns;
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldfld, fCullSw));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, mIsLow));
                il.InsertBefore(anchor, il.Create(OpCodes.Brfalse, anchor));
                il.InsertBefore(anchor, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(anchor, il.Create(OpCodes.Call, mDisLight));
                WidenShortBranches(hlAwake.Body);
                Console.WriteLine("[DeathsDoorPatcher] Enabled HardwareLight Switch/Xbox/LowEnd culling on low/med tiers (680 lights)");
                modified = true;
            }
        }

        // GameTools.isLowEndHardware() -> !DDPortRuntime.IsHighTier()
        var gt = mod.GetType("GameTools");
        var gtLow = gt?.Methods.FirstOrDefault(m => m.Name == "isLowEndHardware" && m.HasBody && m.IsStatic);
        if (gtLow != null)
        {
            gtLow.Body.Variables.Clear();
            gtLow.Body.ExceptionHandlers.Clear();
            var il = gtLow.Body.GetILProcessor();
            il.Clear();
            il.Emit(OpCodes.Call, isHighRef);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Ret);
            Console.WriteLine("[DeathsDoorPatcher] Patched GameTools.isLowEndHardware() -> !DDPortRuntime.IsHighTier()");
            modified = true;
        }

        // DynamicBone.Start(): disable non-essential chains on low; 30 Hz + distant disable on low/med
        var db = mod.GetType("DynamicBone");
        var dbStart = db?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
        if (db != null && dbStart != null)
        {
            var fAllowLow = db.Fields.First(f => f.Name == "allowOnLowEndHardware");
            var fRate = db.Fields.First(f => f.Name == "m_UpdateRate");
            var fDistDis = db.Fields.First(f => f.Name == "m_DistantDisable");
            var fDist = db.Fields.First(f => f.Name == "m_DistanceToObject");

            WidenShortBranches(dbStart.Body);
            var il = dbStart.Body.GetILProcessor();
            var first = dbStart.Body.Instructions[0];
            var lblCheckMed = il.Create(OpCodes.Ldstr, "DD_TIER");
            var lblLowKeep = il.Create(OpCodes.Ldarg_0);

            // if (DD_TIER == "low") { if (!allowOnLowEndHardware) { enabled=false; return; } rate=30; distant=true; dist=25; goto first; }
            il.InsertBefore(first, il.Create(OpCodes.Ldstr, "DD_TIER"));
            il.InsertBefore(first, il.Create(OpCodes.Call, getEnvRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldstr, "low"));
            il.InsertBefore(first, il.Create(OpCodes.Call, strEqRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, lblCheckMed));

            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, fAllowLow));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, lblLowKeep));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, behSetEnabledRef));
            il.InsertBefore(first, il.Create(OpCodes.Ret));

            il.InsertBefore(first, lblLowKeep);
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 30f));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fRate));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fDistDis));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 25f));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fDist));
            il.InsertBefore(first, il.Create(OpCodes.Br, first));

            // if (DD_TIER == "med") { rate=30; distant=true; dist=32; }
            il.InsertBefore(first, lblCheckMed);
            il.InsertBefore(first, il.Create(OpCodes.Call, getEnvRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldstr, "med"));
            il.InsertBefore(first, il.Create(OpCodes.Call, strEqRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 30f));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fRate));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fDistDis));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 32f));
            il.InsertBefore(first, il.Create(OpCodes.Stfld, fDist));

            WidenShortBranches(dbStart.Body);
            Console.WriteLine("[DeathsDoorPatcher] Patched DynamicBone.Start() (cull on low; 30 Hz + distant disable on low/med)");
            modified = true;
        }

        return modified;
    }

    private static bool PatchIdleScriptsAndIK(ModuleDefinition mod, AssemblyDefinition coreAsm, string managedDir)
    {
        using var mscorlibAsm = ReadAssembly(Path.Combine(managedDir, "mscorlib.dll"), managedDir);
        var behSetEnabledRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Behaviour")
            .Methods.First(m => m.Name == "set_enabled" && m.Parameters.Count == 1));
        var objDef = coreAsm.MainModule.GetType("UnityEngine.Object");
        var objNeqRef = mod.ImportReference(objDef.Methods.First(m => m.Name == "op_Inequality" && m.Parameters.Count == 2));
        var compDef = coreAsm.MainModule.GetType("UnityEngine.Component");
        var getTransformRef = mod.ImportReference(compDef.Methods.First(m => m.Name == "get_transform" && m.Parameters.Count == 0));
        var transDef = coreAsm.MainModule.GetType("UnityEngine.Transform");
        var getPosRef = mod.ImportReference(transDef.Methods.First(m => m.Name == "get_position" && m.Parameters.Count == 0));
        var vec3Def = coreAsm.MainModule.GetType("UnityEngine.Vector3");
        var vec3SubRef = mod.ImportReference(vec3Def.Methods.First(m => m.Name == "op_Subtraction" && m.Parameters.Count == 2));
        var vec3SqrMagRef = mod.ImportReference(vec3Def.Methods.First(m => m.Name == "get_sqrMagnitude" && m.Parameters.Count == 0));
        var colorDef = coreAsm.MainModule.GetType("UnityEngine.Color");
        var colorAField = mod.ImportReference(colorDef.Fields.First(f => f.Name == "a"));
        var objGetTypeRef = mod.ImportReference(mscorlibAsm.MainModule.GetType("System.Object")
            .Methods.First(m => m.Name == "GetType" && m.Parameters.Count == 0));
        var typeGetFromHandleRef = mod.ImportReference(mscorlibAsm.MainModule.GetType("System.Type")
            .Methods.First(m => m.Name == "GetTypeFromHandle" && m.Parameters.Count == 1));
        var refreshLocRef = mod.GetType("DDPortRuntime").Methods.First(m => m.Name == "RefreshLocalizedTexts");

        bool modified = false;

        // 1) LocTextTMP.check(): if (this.done && this.deviceType != InputDeviceStyle.Unknown) this.enabled = false;
        var loc = mod.GetType("LocTextTMP");
        var locCheck = loc?.Methods.FirstOrDefault(m => m.Name == "check" && m.HasBody);
        var locDone = loc?.Fields.FirstOrDefault(f => f.Name == "done");
        var locDeviceType = loc?.Fields.FirstOrDefault(f => f.Name == "deviceType");
        if (locCheck != null && locDone != null)
        {
            WidenShortBranches(locCheck.Body);
            var il = locCheck.Body.GetILProcessor();
            foreach (var ret in locCheck.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                var lblRet = il.Create(OpCodes.Ret);
                ret.OpCode = OpCodes.Ldarg_0;
                il.InsertAfter(ret, lblRet);
                il.InsertBefore(lblRet, il.Create(OpCodes.Ldfld, locDone));
                il.InsertBefore(lblRet, il.Create(OpCodes.Brfalse, lblRet));
                if (locDeviceType != null)
                {
                    il.InsertBefore(lblRet, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(lblRet, il.Create(OpCodes.Ldfld, locDeviceType));
                    il.InsertBefore(lblRet, il.Create(OpCodes.Brfalse, lblRet));
                }
                il.InsertBefore(lblRet, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(lblRet, il.Create(OpCodes.Ldc_I4_0));
                il.InsertBefore(lblRet, il.Create(OpCodes.Call, behSetEnabledRef));
            }
            WidenShortBranches(locCheck.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Idle-disabled LocTextTMP after localization & deviceType resolve");
        }

        // 2) LanguageFontSize.Update(): disable self at end of Update()
        var lfs = mod.GetType("LanguageFontSize");
        var lfsUpdate = lfs?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
        if (lfsUpdate != null)
        {
            WidenShortBranches(lfsUpdate.Body);
            var il = lfsUpdate.Body.GetILProcessor();
            foreach (var ret in lfsUpdate.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                ret.OpCode = OpCodes.Ldarg_0;
                var callIns = il.Create(OpCodes.Call, behSetEnabledRef);
                il.InsertAfter(ret, il.Create(OpCodes.Ret));
                il.InsertAfter(ret, callIns);
                il.InsertAfter(ret, il.Create(OpCodes.Ldc_I4_0));
            }
            WidenShortBranches(lfsUpdate.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Idle-disabled LanguageFontSize after Update()");
        }

        // 3) DialogueManager.SetLanguage(string): call DDPortRuntime.RefreshLocalizedTexts()
        var dmSetLang = mod.GetType("DialogueManager")?.Methods
            .FirstOrDefault(m => m.Name == "SetLanguage" && m.HasBody && m.Parameters.Count == 1);
        if (dmSetLang != null)
        {
            WidenShortBranches(dmSetLang.Body);
            var il = dmSetLang.Body.GetILProcessor();
            foreach (var ret in dmSetLang.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                ret.OpCode = OpCodes.Call;
                ret.Operand = refreshLocRef;
                il.InsertAfter(ret, il.Create(OpCodes.Ret));
            }
            WidenShortBranches(dmSetLang.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Hooked DDPortRuntime.RefreshLocalizedTexts() into DialogueManager.SetLanguage()");
        }

        // 4) NPCSpeechBubble: disable in Awake(), re-enable in Open(), disable in Update() when !open && tween <= 0
        var sb = mod.GetType("NPCSpeechBubble");
        if (sb != null)
        {
            var sbAwake = sb.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
            var sbOpen = sb.Methods.FirstOrDefault(m => m.Name == "Open" && m.HasBody);
            var sbUpd = sb.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            var fOpen = sb.Fields.FirstOrDefault(f => f.Name == "open");
            var fTween = sb.Fields.FirstOrDefault(f => f.Name == "tween");
            if (sbAwake != null && sbOpen != null && sbUpd != null && fOpen != null && fTween != null)
            {
                WidenShortBranches(sbAwake.Body);
                var ail = sbAwake.Body.GetILProcessor();
                var aret = sbAwake.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                ail.InsertBefore(aret, ail.Create(OpCodes.Ldarg_0));
                ail.InsertBefore(aret, ail.Create(OpCodes.Ldc_I4_0));
                ail.InsertBefore(aret, ail.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(sbAwake.Body);

                var oil = sbOpen.Body.GetILProcessor();
                var ofirst = sbOpen.Body.Instructions[0];
                oil.InsertBefore(ofirst, oil.Create(OpCodes.Ldarg_0));
                oil.InsertBefore(ofirst, oil.Create(OpCodes.Ldc_I4_1));
                oil.InsertBefore(ofirst, oil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(sbOpen.Body);

                WidenShortBranches(sbUpd.Body);
                var uil = sbUpd.Body.GetILProcessor();
                var uret = sbUpd.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldfld, fOpen));
                uil.InsertBefore(uret, uil.Create(OpCodes.Brtrue, uret));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldfld, fTween));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldc_R4, 0f));
                uil.InsertBefore(uret, uil.Create(OpCodes.Bgt, uret));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldc_I4_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(sbUpd.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled closed NPCSpeechBubble instances");
            }
        }

        // 5) UIFlash: re-enable in doFlash(), disable in Update() when alpha <= 0
        var uf = mod.GetType("UIFlash");
        if (uf != null)
        {
            var ufFlash = uf.Methods.FirstOrDefault(m => m.Name == "doFlash" && m.HasBody);
            var ufUpd = uf.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            var fAlpha = uf.Fields.FirstOrDefault(f => f.Name == "alpha");
            if (ufFlash != null && ufUpd != null && fAlpha != null)
            {
                var fil = ufFlash.Body.GetILProcessor();
                var ffirst = ufFlash.Body.Instructions[0];
                fil.InsertBefore(ffirst, fil.Create(OpCodes.Ldarg_0));
                fil.InsertBefore(ffirst, fil.Create(OpCodes.Ldc_I4_1));
                fil.InsertBefore(ffirst, fil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(ufFlash.Body);

                WidenShortBranches(ufUpd.Body);
                var uil = ufUpd.Body.GetILProcessor();
                var uret = ufUpd.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldfld, fAlpha));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldc_R4, 0f));
                uil.InsertBefore(uret, uil.Create(OpCodes.Bgt, uret));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Ldc_I4_0));
                uil.InsertBefore(uret, uil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(ufUpd.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled inactive UIFlash instances");
            }
        }

        // 6) UIObject: skip Update() without focus, enable on gainFocus(), disable exact UIButton/UIAction on Start()/loseFocus()
        var uio = mod.GetType("UIObject");
        var uiBtn = mod.GetType("UIButton");
        var uiAct = mod.GetType("UIAction");
        if (uio != null && uiBtn != null && uiAct != null)
        {
            var fHasCtrl = uio.Fields.FirstOrDefault(f => f.Name == "hasControl");
            var mUpd = uio.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            var mGain = uio.Methods.FirstOrDefault(m => m.Name == "gainFocus" && m.HasBody);
            var mStart = uio.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
            var mLose = uio.Methods.FirstOrDefault(m => m.Name == "loseFocus" && m.HasBody);
            if (fHasCtrl != null && mUpd != null && mGain != null && mStart != null && mLose != null)
            {
                WidenShortBranches(mUpd.Body);
                var uil = mUpd.Body.GetILProcessor();
                var ufirst = mUpd.Body.Instructions[0];
                uil.InsertBefore(ufirst, uil.Create(OpCodes.Ldarg_0));
                uil.InsertBefore(ufirst, uil.Create(OpCodes.Ldfld, fHasCtrl));
                uil.InsertBefore(ufirst, uil.Create(OpCodes.Brtrue, ufirst));
                uil.InsertBefore(ufirst, uil.Create(OpCodes.Ret));
                WidenShortBranches(mUpd.Body);

                var gil = mGain.Body.GetILProcessor();
                var gfirst = mGain.Body.Instructions[0];
                gil.InsertBefore(gfirst, gil.Create(OpCodes.Ldarg_0));
                gil.InsertBefore(gfirst, gil.Create(OpCodes.Ldc_I4_1));
                gil.InsertBefore(gfirst, gil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(mGain.Body);

                foreach (var target in new[] { mStart, mLose })
                {
                    WidenShortBranches(target.Body);
                    var il = target.Body.GetILProcessor();
                    var ret = target.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                    var lblDisable = il.Create(OpCodes.Ldarg_0);
                    // if (!hasControl && (GetType() == typeof(UIButton) || GetType() == typeof(UIAction))) enabled = false;
                    il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(ret, il.Create(OpCodes.Ldfld, fHasCtrl));
                    il.InsertBefore(ret, il.Create(OpCodes.Brtrue, ret));
                    il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, objGetTypeRef));
                    il.InsertBefore(ret, il.Create(OpCodes.Ldtoken, uiBtn));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, typeGetFromHandleRef));
                    il.InsertBefore(ret, il.Create(OpCodes.Beq, lblDisable));
                    il.InsertBefore(ret, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, objGetTypeRef));
                    il.InsertBefore(ret, il.Create(OpCodes.Ldtoken, uiAct));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, typeGetFromHandleRef));
                    il.InsertBefore(ret, il.Create(OpCodes.Bne_Un, ret));
                    il.InsertBefore(ret, lblDisable);
                    il.InsertBefore(ret, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(ret, il.Create(OpCodes.Call, behSetEnabledRef));
                    WidenShortBranches(target.Body);
                }
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled unfocused UIButton/UIAction & gated UIObject.Update()");
            }
        }

        // 7) ButtonPromptArea: re-enable in OnTriggerEnter/Stay, idle-disable at end of FixedUpdate()
        var bpa = mod.GetType("ButtonPromptArea");
        if (bpa != null)
        {
            var mEnter = bpa.Methods.FirstOrDefault(m => m.Name == "OnTriggerEnter" && m.HasBody);
            var mStay = bpa.Methods.FirstOrDefault(m => m.Name == "OnTriggerStay" && m.HasBody);
            var mFix = bpa.Methods.FirstOrDefault(m => m.Name == "FixedUpdate" && m.HasBody);
            var fInit = bpa.Fields.FirstOrDefault(f => f.Name == "initialised");
            var fPdone = bpa.Fields.FirstOrDefault(f => f.Name == "promptDone");
            var fInRange = bpa.Fields.FirstOrDefault(f => f.Name == "inRange");
            var fTrig = bpa.Fields.FirstOrDefault(f => f.Name == "triggered");
            var fTimer = bpa.Fields.FirstOrDefault(f => f.Name == "timer");
            var fPntCol = bpa.Fields.FirstOrDefault(f => f.Name == "placeNameTextColor");
            if (mEnter != null && mStay != null && mFix != null && fInit != null && fPdone != null &&
                fInRange != null && fTrig != null && fTimer != null && fPntCol != null)
            {
                foreach (var trigM in new[] { mEnter, mStay })
                {
                    var il = trigM.Body.GetILProcessor();
                    var first = trigM.Body.Instructions[0];
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
                    il.InsertBefore(first, il.Create(OpCodes.Call, behSetEnabledRef));
                    WidenShortBranches(trigM.Body);
                }
                WidenShortBranches(mFix.Body);
                var fil = mFix.Body.GetILProcessor();
                foreach (var ret in mFix.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = fil.Create(OpCodes.Ret);
                    ret.OpCode = OpCodes.Ldarg_0;
                    fil.InsertAfter(ret, lblRet);
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, fInit));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Brfalse, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, fPdone));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Brfalse, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, fInRange));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Brtrue, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, fTrig));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Brtrue, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, fTimer));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldc_R4, 0f));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Blt, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldflda, fPntCol));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldfld, colorAField));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldc_R4, 0.001f));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Bgt, lblRet));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldarg_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Ldc_I4_0));
                    fil.InsertBefore(lblRet, fil.Create(OpCodes.Call, behSetEnabledRef));
                }
                WidenShortBranches(mFix.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled out-of-range ButtonPromptArea instances");
            }
        }

        // 8) SineFloat.Update(): skip when > 55m (sqrMag > 3025f) from CameraMovementControl.instance
        var sf = mod.GetType("SineFloat");
        var cmc = mod.GetType("CameraMovementControl");
        var cmcInst = cmc?.Fields.FirstOrDefault(f => f.Name == "instance" && f.IsStatic);
        var sfUpd = sf?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
        var sfStartPos = sf?.Fields.FirstOrDefault(f => f.Name == "startPos");
        if (sfUpd != null && sfStartPos != null && cmcInst != null)
        {
            sfUpd.Body.InitLocals = true;
            var vDiff = new VariableDefinition(mod.ImportReference(vec3Def));
            sfUpd.Body.Variables.Add(vDiff);
            WidenShortBranches(sfUpd.Body);
            var il = sfUpd.Body.GetILProcessor();
            var first = sfUpd.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, cmcInst));
            il.InsertBefore(first, il.Create(OpCodes.Ldnull));
            il.InsertBefore(first, il.Create(OpCodes.Call, objNeqRef));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Ldfld, sfStartPos));
            il.InsertBefore(first, il.Create(OpCodes.Ldsfld, cmcInst));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, getTransformRef));
            il.InsertBefore(first, il.Create(OpCodes.Callvirt, getPosRef));
            il.InsertBefore(first, il.Create(OpCodes.Call, vec3SubRef));
            il.InsertBefore(first, il.Create(OpCodes.Stloc, vDiff));
            il.InsertBefore(first, il.Create(OpCodes.Ldloca, vDiff));
            il.InsertBefore(first, il.Create(OpCodes.Call, vec3SqrMagRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 3025f));
            il.InsertBefore(first, il.Create(OpCodes.Ble_Un, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            WidenShortBranches(sfUpd.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Distance-culled SineFloat.Update() (> 55m from camera)");
        }

        // 9) RootMotion.SolverManager: skip Update()/LateUpdate() on LookAtIK when IKPositionWeight <= 0.001f
        var sm = mod.GetType("RootMotion.SolverManager");
        var lookIk = mod.GetType("RootMotion.FinalIK.LookAtIK");
        var ikSolverField = lookIk?.Fields.FirstOrDefault(f => f.Name == "solver");
        var ikWeightField = mod.GetType("RootMotion.FinalIK.IKSolver")?.Fields
            .FirstOrDefault(f => f.Name == "IKPositionWeight");
        if (sm != null && lookIk != null && ikSolverField != null && ikWeightField != null)
        {
            foreach (string mname in new[] { "Update", "LateUpdate" })
            {
                var mm = sm.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (mm == null) continue;
                mm.Body.InitLocals = true;
                var vLook = new VariableDefinition(lookIk);
                mm.Body.Variables.Add(vLook);
                WidenShortBranches(mm.Body);
                var il = mm.Body.GetILProcessor();
                var first = mm.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Isinst, lookIk));
                il.InsertBefore(first, il.Create(OpCodes.Stloc, vLook));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vLook));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vLook));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, ikSolverField));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldloc, vLook));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, ikSolverField));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, ikWeightField));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0.001f));
                il.InsertBefore(first, il.Create(OpCodes.Bgt_Un, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                WidenShortBranches(mm.Body);
            }
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Skipped idle LookAtIK SolverManager Update()/LateUpdate() when weight <= 0.001");
        }

        // 10) LightDistanceControl.Update(): throttle 4x on non-high tiers
        var ldc = mod.GetType("LightDistanceControl");
        var ldcUpd = ldc?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
        var isHighMethod = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "IsHighTier");
        var timeGetFrameCount = coreAsm.MainModule.GetType("UnityEngine.Time")?.Methods
            .FirstOrDefault(m => m.Name == "get_frameCount" && m.Parameters.Count == 0);
        var objGetInstanceId = objDef.Methods.FirstOrDefault(m => m.Name == "GetInstanceID" && m.Parameters.Count == 0);
        if (ldcUpd != null && isHighMethod != null && timeGetFrameCount != null && objGetInstanceId != null)
        {
            var timeGetFrameCountRef = mod.ImportReference(timeGetFrameCount);
            var objGetInstanceIdRef = mod.ImportReference(objGetInstanceId);
            WidenShortBranches(ldcUpd.Body);
            var il = ldcUpd.Body.GetILProcessor();
            var first = ldcUpd.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Call, isHighMethod));
            il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
            il.InsertBefore(first, il.Create(OpCodes.Call, timeGetFrameCountRef));
            il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(first, il.Create(OpCodes.Call, objGetInstanceIdRef));
            il.InsertBefore(first, il.Create(OpCodes.Xor));
            il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_3));
            il.InsertBefore(first, il.Create(OpCodes.And));
            il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
            il.InsertBefore(first, il.Create(OpCodes.Ret));
            WidenShortBranches(ldcUpd.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Throttled LightDistanceControl.Update() 4x on low/med tiers");
        }

        var getGoRef2 = mod.ImportReference(compDef.Methods.First(m => m.Name == "get_gameObject" && m.Parameters.Count == 0));
        var goCompareTagRef2 = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.GameObject")
            .Methods.First(m => m.Name == "CompareTag" && m.Parameters.Count == 1));

        // 11) ButtonPrompt: idle-disable hidden prompts + their Canvases via SetPortActive(bool)
        var bp = mod.GetType("ButtonPrompt");
        var bpSetActive = bp?.Methods.FirstOrDefault(m => m.Name == "SetPortActive");
        if (bp != null && bpSetActive != null)
        {
            var bpSetVis = bp.Methods.FirstOrDefault(m => m.Name == "SetVisible" && m.HasBody);
            var bpSetPrompt = bp.Methods.FirstOrDefault(m => m.Name == "SetPrompt" && m.HasBody);
            var bpUpdVis = bp.Methods.FirstOrDefault(m => m.Name == "updateVisible" && m.HasBody);
            var fVis = bp.Fields.FirstOrDefault(f => f.Name == "isVisible");
            var fTween = bp.Fields.FirstOrDefault(f => f.Name == "visibleTween");
            var fResize = bp.Fields.FirstOrDefault(f => f.Name == "resize");
            var fRetrig = bp.Fields.FirstOrDefault(f => f.Name == "reTriggerTimer");
            if (bpSetVis != null && bpSetPrompt != null && bpUpdVis != null &&
                fVis != null && fTween != null && fResize != null && fRetrig != null)
            {
                foreach (var wakeM in new[] { bpSetVis, bpSetPrompt })
                {
                    WidenShortBranches(wakeM.Body);
                    var wil = wakeM.Body.GetILProcessor();
                    var wfirst = wakeM.Body.Instructions[0];
                    wil.InsertBefore(wfirst, wil.Create(OpCodes.Ldarg_0));
                    wil.InsertBefore(wfirst, wil.Create(OpCodes.Ldc_I4_1));
                    wil.InsertBefore(wfirst, wil.Create(OpCodes.Callvirt, bpSetActive));
                    WidenShortBranches(wakeM.Body);
                }
                WidenShortBranches(bpUpdVis.Body);
                var vil = bpUpdVis.Body.GetILProcessor();
                foreach (var ret in bpUpdVis.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = vil.Create(OpCodes.Ret);
                    ret.OpCode = OpCodes.Ldarg_0;
                    vil.InsertAfter(ret, lblRet);
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldfld, fVis));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Brtrue, lblRet));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldfld, fTween));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldc_R4, 1f));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Blt_Un, lblRet));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldfld, fResize));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldc_R4, 0f));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Bgt, lblRet));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldfld, fRetrig));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldc_R4, 0f));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Bgt, lblRet));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Ldc_I4_0));
                    vil.InsertBefore(lblRet, vil.Create(OpCodes.Callvirt, bpSetActive));
                }
                WidenShortBranches(bpUpdVis.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled hidden ButtonPrompt + Canvas instances via SetPortActive()");
            }
        }

        // 12) GroundSensor: throttle non-Player PhysX raycasts (0.1s staggered) & skip > 45m on low/med
        var gs = mod.GetType("GroundSensor");
        if (gs != null && isHighMethod != null && objGetInstanceId != null)
        {
            var objGetInstanceIdRef = mod.ImportReference(objGetInstanceId);
            var gsStart = gs.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
            var gsLate = gs.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && m.HasBody);
            var fBetween = gs.Fields.FirstOrDefault(f => f.Name == "timeBetweenChecks");
            var fCheckTimer = gs.Fields.FirstOrDefault(f => f.Name == "checkTimer");
            if (gsStart != null && fBetween != null && fCheckTimer != null)
            {
                WidenShortBranches(gsStart.Body);
                var sil = gsStart.Body.GetILProcessor();
                foreach (var ret in gsStart.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = sil.Create(OpCodes.Ret);
                    var lblNonPlayer = sil.Create(OpCodes.Ldarg_0);
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = isHighMethod;
                    sil.InsertAfter(ret, lblRet);
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Brtrue, lblRet));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Call, getGoRef2));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldstr, "Player"));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Callvirt, goCompareTagRef2));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Brfalse, lblNonPlayer));
                    // Player GroundSensor: 25 Hz (0.015s interval) instead of 50 Hz on low/med tiers
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldfld, fBetween));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_R4, 0.015f));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Bge_Un, lblRet));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_R4, 0.015f));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Stfld, fBetween));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Br, lblRet));
                    sil.InsertBefore(lblRet, lblNonPlayer);
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldfld, fBetween));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_R4, 0.1f));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Bge_Un, lblRet));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_R4, 0.1f));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Stfld, fBetween));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldarg_0));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Call, objGetInstanceIdRef));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_I4_7));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.And));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Conv_R4));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Ldc_R4, 0.0125f));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Mul));
                    sil.InsertBefore(lblRet, sil.Create(OpCodes.Stfld, fCheckTimer));
                }
                WidenShortBranches(gsStart.Body);
            }
            var gsSafe = gs.Methods.FirstOrDefault(m => m.Name == "checkSafePos" && m.HasBody);
            if (gsSafe != null && timeGetFrameCount != null)
            {
                var tfcGs = mod.ImportReference(timeGetFrameCount);
                WidenShortBranches(gsSafe.Body);
                var sfil = gsSafe.Body.GetILProcessor();
                var sfFirst = gsSafe.Body.Instructions[0];
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Call, isHighMethod));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Brtrue, sfFirst));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Call, tfcGs));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Ldc_I4_3));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.And));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Brfalse, sfFirst));
                sfil.InsertBefore(sfFirst, sfil.Create(OpCodes.Ret));
                WidenShortBranches(gsSafe.Body);
            }
            if (gsLate != null && cmcInst != null)
            {
                gsLate.Body.InitLocals = true;
                var vGsDiff = new VariableDefinition(mod.ImportReference(vec3Def));
                gsLate.Body.Variables.Add(vGsDiff);
                WidenShortBranches(gsLate.Body);
                var lil = gsLate.Body.GetILProcessor();
                var first = gsLate.Body.Instructions[0];
                lil.InsertBefore(first, lil.Create(OpCodes.Call, isHighMethod));
                lil.InsertBefore(first, lil.Create(OpCodes.Brtrue, first));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldarg_0));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, getGoRef2));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldstr, "Player"));
                lil.InsertBefore(first, lil.Create(OpCodes.Callvirt, goCompareTagRef2));
                lil.InsertBefore(first, lil.Create(OpCodes.Brtrue, first));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldsfld, cmcInst));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldnull));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, objNeqRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Brfalse, first));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldarg_0));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, getTransformRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Callvirt, getPosRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldsfld, cmcInst));
                lil.InsertBefore(first, lil.Create(OpCodes.Callvirt, getTransformRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Callvirt, getPosRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, vec3SubRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Stloc, vGsDiff));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldloca, vGsDiff));
                lil.InsertBefore(first, lil.Create(OpCodes.Call, vec3SqrMagRef));
                lil.InsertBefore(first, lil.Create(OpCodes.Ldc_R4, 2025f));
                lil.InsertBefore(first, lil.Create(OpCodes.Ble_Un, first));
                lil.InsertBefore(first, lil.Create(OpCodes.Ret));
                WidenShortBranches(gsLate.Body);
            }
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Throttled non-Player GroundSensor raycasts (0.1s staggered + >45m cull)");
        }

        // 13) Throttle idle PointOfInterest, LevelChunk, NPCCharacter, ForestSpirit
        if (timeGetFrameCount != null && objGetInstanceId != null)
        {
            var tfcRef = mod.ImportReference(timeGetFrameCount);
            var oidRef = mod.ImportReference(objGetInstanceId);

            var poi = mod.GetType("PointOfInterest");
            var poiFix = poi?.Methods.FirstOrDefault(m => m.Name == "FixedUpdate" && m.HasBody);
            var poiPct = poi?.Fields.FirstOrDefault(f => f.Name == "percent");
            if (poiFix != null && poiPct != null)
            {
                WidenShortBranches(poiFix.Body);
                var il = poiFix.Body.GetILProcessor();
                var first = poiFix.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, poiPct));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(first, il.Create(OpCodes.Bgt, first));
                il.InsertBefore(first, il.Create(OpCodes.Call, tfcRef));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, oidRef));
                il.InsertBefore(first, il.Create(OpCodes.Xor));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                WidenShortBranches(poiFix.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled idle PointOfInterest.FixedUpdate() 4x");
            }

            var lc = mod.GetType("LevelChunk");
            var lcLate = lc?.Methods.FirstOrDefault(m => m.Name == "LateUpdate" && m.HasBody);
            var lcInit = lc?.Fields.FirstOrDefault(f => f.Name == "initialized");
            if (lcLate != null && lcInit != null)
            {
                WidenShortBranches(lcLate.Body);
                var il = lcLate.Body.GetILProcessor();
                var first = lcLate.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, lcInit));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Call, tfcRef));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, oidRef));
                il.InsertBefore(first, il.Create(OpCodes.Xor));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                WidenShortBranches(lcLate.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled initialized LevelChunk.LateUpdate() 4x");
            }

            var npc = mod.GetType("NPCCharacter");
            var npcFix = npc?.Methods.FirstOrDefault(m => m.Name == "FixedUpdate" && m.HasBody);
            var fActive = npc?.Fields.FirstOrDefault(f => f.Name == "activeForInput");
            var fListen = npc?.Fields.FirstOrDefault(f => f.Name == "listen");
            var fTrigDel = npc?.Fields.FirstOrDefault(f => f.Name == "triggerDelay");
            var fAskDel = npc?.Fields.FirstOrDefault(f => f.Name == "askDelay");
            var fClose = npc?.Fields.FirstOrDefault(f => f.Name == "closeTimer");
            var fCamTw = npc?.Fields.FirstOrDefault(f => f.Name == "camFocusTween");
            if (npcFix != null && fActive != null && fListen != null && fTrigDel != null &&
                fAskDel != null && fClose != null && fCamTw != null)
            {
                WidenShortBranches(npcFix.Body);
                var il = npcFix.Body.GetILProcessor();
                var first = npcFix.Body.Instructions[0];
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fActive));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fListen));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                foreach (var ff in new[] { fTrigDel, fAskDel, fClose, fCamTw })
                {
                    il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(first, il.Create(OpCodes.Ldfld, ff));
                    il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
                    il.InsertBefore(first, il.Create(OpCodes.Bgt, first));
                }
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                WidenShortBranches(npcFix.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-guarded NPCCharacter.FixedUpdate()");
            }

            var fs = mod.GetType("ForestSpirit");
            var fsFix = fs?.Methods.FirstOrDefault(m => m.Name == "FixedUpdate" && m.HasBody);
            var fsInit = fs?.Fields.FirstOrDefault(f => f.Name == "isInitialised");
            var fsAdded = fs?.Fields.FirstOrDefault(f => f.Name == "didAddToList");
            var fsState = fs?.Fields.FirstOrDefault(f => f.Name == "state");
            var fsFear = fs?.Fields.FirstOrDefault(f => f.Name == "fearAnimTween");
            if (fsFix != null && fsInit != null && fsAdded != null && fsState != null && fsFear != null)
            {
                WidenShortBranches(fsFix.Body);
                var il = fsFix.Body.GetILProcessor();
                var first = fsFix.Body.Instructions[0];
                var activeCheck = il.Create(OpCodes.Call, isHighMethod);
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fsInit));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fsAdded));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fsState));
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, activeCheck));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Ldfld, fsFear));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_R4, 0f));
                il.InsertBefore(first, il.Create(OpCodes.Bgt, activeCheck));
                // Idle: 4x throttle on all tiers
                il.InsertBefore(first, il.Create(OpCodes.Call, tfcRef));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, oidRef));
                il.InsertBefore(first, il.Create(OpCodes.Xor));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_3));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                // Active (conga/feared): 2x throttle on low/med tiers
                il.InsertBefore(first, activeCheck);
                il.InsertBefore(first, il.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, il.Create(OpCodes.Call, tfcRef));
                il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, il.Create(OpCodes.Call, oidRef));
                il.InsertBefore(first, il.Create(OpCodes.Xor));
                il.InsertBefore(first, il.Create(OpCodes.Ldc_I4_1));
                il.InsertBefore(first, il.Create(OpCodes.And));
                il.InsertBefore(first, il.Create(OpCodes.Brfalse, first));
                il.InsertBefore(first, il.Create(OpCodes.Ret));
                WidenShortBranches(fsFix.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled ForestSpirit.FixedUpdate() (4x idle, 2x active on low/med)");
            }
        }

        // 14) Fix SkinnedMeshFixer.fixMeshesBounds(): normalize localBounds by rootBone.lossyScale
        var smfType = mod.GetType("SkinnedMeshFixer");
        var smfFix = smfType?.Methods.FirstOrDefault(m => m.Name == "fixMeshesBounds" && m.HasBody);
        var smfMaxSize = smfType?.Fields.FirstOrDefault(f => f.Name == "maxSize");
        var normSmrMethod = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "NormalizeSmrBounds");
        var smrRef2 = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.SkinnedMeshRenderer"));
        var compRef2 = mod.ImportReference(compDef);
        var getCompsInChildRef2 = mod.ImportReference(compDef.Methods.First(m =>
            m.Name == "GetComponentsInChildren" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "System.Type"));
        if (smfFix != null && smfMaxSize != null && normSmrMethod != null)
        {
            smfFix.Body.Variables.Clear();
            smfFix.Body.ExceptionHandlers.Clear();
            smfFix.Body.InitLocals = true;
            var sArr = new VariableDefinition(new ArrayType(compRef2));
            var sI = new VariableDefinition(mod.TypeSystem.Int32);
            smfFix.Body.Variables.Add(sArr);
            smfFix.Body.Variables.Add(sI);
            var sil = smfFix.Body.GetILProcessor();
            sil.Clear();
            var sRet = sil.Create(OpCodes.Ret);
            var sCond = sil.Create(OpCodes.Ldloc, sI);
            sil.Emit(OpCodes.Ldarg_0);
            sil.Emit(OpCodes.Ldtoken, smrRef2);
            sil.Emit(OpCodes.Call, typeGetFromHandleRef);
            sil.Emit(OpCodes.Call, getCompsInChildRef2);
            sil.Emit(OpCodes.Stloc, sArr);
            sil.Emit(OpCodes.Ldloc, sArr);
            sil.Emit(OpCodes.Brfalse, sRet);
            sil.Emit(OpCodes.Ldc_I4_0);
            sil.Emit(OpCodes.Stloc, sI);
            sil.Emit(OpCodes.Br, sCond);
            var sBody = sil.Create(OpCodes.Ldloc, sArr);
            sil.Append(sBody);
            sil.Emit(OpCodes.Ldloc, sI);
            sil.Emit(OpCodes.Ldelem_Ref);
            sil.Emit(OpCodes.Isinst, smrRef2);
            sil.Emit(OpCodes.Ldarg_0);
            sil.Emit(OpCodes.Ldfld, smfMaxSize);
            sil.Emit(OpCodes.Call, normSmrMethod);
            sil.Emit(OpCodes.Ldloc, sI);
            sil.Emit(OpCodes.Ldc_I4_1);
            sil.Emit(OpCodes.Add);
            sil.Emit(OpCodes.Stloc, sI);
            sil.Append(sCond);
            sil.Emit(OpCodes.Ldloc, sArr);
            sil.Emit(OpCodes.Ldlen);
            sil.Emit(OpCodes.Conv_I4);
            sil.Emit(OpCodes.Blt, sBody);
            sil.Append(sRet);
            WidenShortBranches(smfFix.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Fixed SkinnedMeshFixer.fixMeshesBounds() Blender lossyScale AABB blowup");
        }

        // 14b) Idle-disable BushWobble (317x in level22; wakes on OnTriggerStay) and disable
        //      CardinalWindObject (192x) / WindObject on non-high tiers (after Start() init).
        if (isHighMethod != null)
        {
            var bwType = mod.GetType("BushWobble");
            var bwStart = bwType?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
            var bwUpd = bwType?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            var bwTrig = bwType?.Methods.FirstOrDefault(m => m.Name == "OnTriggerStay" && m.HasBody);
            var bwTimer = bwType?.Fields.FirstOrDefault(f => f.Name == "timer");
            if (bwStart != null && bwUpd != null && bwTrig != null && bwTimer != null)
            {
                WidenShortBranches(bwStart.Body);
                var bsil = bwStart.Body.GetILProcessor();
                foreach (var ret in bwStart.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = bsil.Create(OpCodes.Ret);
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = isHighMethod;
                    bsil.InsertAfter(ret, lblRet);
                    bsil.InsertBefore(lblRet, bsil.Create(OpCodes.Brtrue, lblRet));
                    bsil.InsertBefore(lblRet, bsil.Create(OpCodes.Ldarg_0));
                    bsil.InsertBefore(lblRet, bsil.Create(OpCodes.Ldc_I4_0));
                    bsil.InsertBefore(lblRet, bsil.Create(OpCodes.Call, behSetEnabledRef));
                }
                WidenShortBranches(bwStart.Body);

                WidenShortBranches(bwTrig.Body);
                var btil = bwTrig.Body.GetILProcessor();
                var btFirst = bwTrig.Body.Instructions[0];
                btil.InsertBefore(btFirst, btil.Create(OpCodes.Ldarg_0));
                btil.InsertBefore(btFirst, btil.Create(OpCodes.Ldc_I4_1));
                btil.InsertBefore(btFirst, btil.Create(OpCodes.Call, behSetEnabledRef));
                WidenShortBranches(bwTrig.Body);

                WidenShortBranches(bwUpd.Body);
                var buil = bwUpd.Body.GetILProcessor();
                foreach (var ret in bwUpd.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = buil.Create(OpCodes.Ret);
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = isHighMethod;
                    buil.InsertAfter(ret, lblRet);
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Brtrue, lblRet));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Ldarg_0));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Ldfld, bwTimer));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Ldc_R4, 0f));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Bgt, lblRet));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Ldarg_0));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Ldc_I4_0));
                    buil.InsertBefore(lblRet, buil.Create(OpCodes.Call, behSetEnabledRef));
                }
                WidenShortBranches(bwUpd.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Idle-disabled BushWobble on non-high tiers (wakes on OnTriggerStay)");
            }

            int windDisabled = 0;
            foreach (string wName in new[] { "CardinalWindObject", "WindObject" })
            {
                var wm = mod.GetType(wName)?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
                if (wm == null) continue;
                WidenShortBranches(wm.Body);
                var wil = wm.Body.GetILProcessor();
                foreach (var ret in wm.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
                {
                    var lblRet = wil.Create(OpCodes.Ret);
                    ret.OpCode = OpCodes.Call;
                    ret.Operand = isHighMethod;
                    wil.InsertAfter(ret, lblRet);
                    wil.InsertBefore(lblRet, wil.Create(OpCodes.Brtrue, lblRet));
                    wil.InsertBefore(lblRet, wil.Create(OpCodes.Ldarg_0));
                    wil.InsertBefore(lblRet, wil.Create(OpCodes.Ldc_I4_0));
                    wil.InsertBefore(lblRet, wil.Create(OpCodes.Call, behSetEnabledRef));
                }
                WidenShortBranches(wm.Body);
                windDisabled++;
            }
            if (windDisabled > 0)
            {
                modified = true;
                Console.WriteLine($"[DeathsDoorPatcher] Disabled {windDisabled} wind scripts (CardinalWindObject/WindObject) after Start() on non-high tiers");
            }
        }

        // 15) Distance-cull off-screen Update() loops (+ 4x pre-throttle before get_transform on decorative ones)
        if (cmcInst != null)
        {
            var distTargets = new (string TypeName, float MaxDistSq, bool Throttle4x)[]
            {
                ("HookshotPost", 2025f, false),
                ("DoorSecretGlow", 2025f, true),
                ("Pulser", 2025f, true),
                ("Shine", 2025f, true),
                ("HallCrow", 1600f, true),
                ("SinWobbleScale", 1600f, true),
            };
            var tfc15 = timeGetFrameCount != null ? mod.ImportReference(timeGetFrameCount) : null;
            var oid15 = objGetInstanceId != null ? mod.ImportReference(objGetInstanceId) : null;
            int dcCount = 0;
            foreach (var (tName, maxDistSq, throttle4x) in distTargets)
            {
                var tm = mod.GetType(tName)?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
                if (tm == null) continue;
                tm.Body.InitLocals = true;
                var vD = new VariableDefinition(mod.ImportReference(vec3Def));
                tm.Body.Variables.Add(vD);
                WidenShortBranches(tm.Body);
                var dil = tm.Body.GetILProcessor();
                var dFirst = tm.Body.Instructions[0];
                var dDistCheck = dil.Create(OpCodes.Ldsfld, cmcInst);
                dil.InsertBefore(dFirst, dDistCheck);
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ldnull));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Call, objNeqRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Brfalse, dFirst));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ldarg_0));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Call, getTransformRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Callvirt, getPosRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ldsfld, cmcInst));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Callvirt, getTransformRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Callvirt, getPosRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Call, vec3SubRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Stloc, vD));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ldloca, vD));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Call, vec3SqrMagRef));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ldc_R4, maxDistSq));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ble_Un, dFirst));
                dil.InsertBefore(dFirst, dil.Create(OpCodes.Ret));
                if (throttle4x && isHighMethod != null && tfc15 != null && oid15 != null)
                {
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Call, isHighMethod));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Brtrue, dDistCheck));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Call, tfc15));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Ldarg_0));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Call, oid15));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Xor));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Ldc_I4_3));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.And));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Brfalse, dDistCheck));
                    dil.InsertBefore(dDistCheck, dil.Create(OpCodes.Ret));
                }
                WidenShortBranches(tm.Body);
                dcCount++;
            }
            if (dcCount > 0)
            {
                modified = true;
                Console.WriteLine($"[DeathsDoorPatcher] Distance-culled {dcCount} off-screen Update() loops (+ 4x pre-throttle on DoorSecretGlow/Pulser/Shine/HallCrow/SinWobbleScale)");
            }
        }

        // 16) Halve ObjectRing.count (12 -> 6) on low tier when DD_FULL_DECOR != 1
        // (_FORESTMOTHER_BOSS spawns 12 runtime Animator + SMR base leaves via ObjectRing.generate()).
        var orType = mod.GetType("ObjectRing");
        var orGen = orType?.Methods.FirstOrDefault(m => m.Name == "generate" && m.HasBody);
        var orCount = orType?.Fields.FirstOrDefault(f => f.Name == "count");
        if (orGen != null && orCount != null)
        {
            using var msAsm16 = ReadAssembly(Path.Combine(managedDir, "mscorlib.dll"), managedDir);
            var getEnv16 = mod.ImportReference(msAsm16.MainModule.GetType("System.Environment")
                .Methods.First(m => m.Name == "GetEnvironmentVariable" && m.Parameters.Count == 1));
            var strEq16 = mod.ImportReference(msAsm16.MainModule.GetType("System.String")
                .Methods.First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));
            WidenShortBranches(orGen.Body);
            var oil16 = orGen.Body.GetILProcessor();
            var first16 = orGen.Body.Instructions[0];
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldstr, "DD_TIER"));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Call, getEnv16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldstr, "low"));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Call, strEq16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Brfalse, first16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldstr, "DD_FULL_DECOR"));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Call, getEnv16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldstr, "1"));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Call, strEq16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Brtrue, first16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldarg_0));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldfld, orCount));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldc_I4_6));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ble, first16));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldarg_0));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldarg_0));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldfld, orCount));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Ldc_I4_2));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Div));
            oil16.InsertBefore(first16, oil16.Create(OpCodes.Stfld, orCount));
            WidenShortBranches(orGen.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Halved ObjectRing.count (12 -> 6) on low tier");
        }

        // 17) Throttle ForestSpiritController.updateCulling() from 50 Hz -> ~6 Hz (every 8th frame)
        var fscType = mod.GetType("ForestSpiritController");
        var fscCull = fscType?.Methods.FirstOrDefault(m => m.Name == "updateCulling" && m.HasBody);
        if (fscCull != null && timeGetFrameCount != null)
        {
            var tfc17 = mod.ImportReference(timeGetFrameCount);
            WidenShortBranches(fscCull.Body);
            var il17 = fscCull.Body.GetILProcessor();
            var first17 = fscCull.Body.Instructions[0];
            il17.InsertBefore(first17, il17.Create(OpCodes.Call, tfc17));
            il17.InsertBefore(first17, il17.Create(OpCodes.Ldc_I4_7));
            il17.InsertBefore(first17, il17.Create(OpCodes.And));
            il17.InsertBefore(first17, il17.Create(OpCodes.Brfalse, first17));
            il17.InsertBefore(first17, il17.Create(OpCodes.Ret));
            WidenShortBranches(fscCull.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Throttled ForestSpiritController.updateCulling() 8x (~6 Hz)");
        }

        // 18) CookieGenerator: on DD_TIER=low (unless DD_COOKIES=1), clear theLight.cookie and disable
        // CookieGenerator so it never triggers full-scene ForwardAdd (DIRECTIONAL_COOKIE) or fb7 256x256 blits.
        // On med tier (or DD_COOKIES=1), downscale 1024x1024 RT -> 256x256 and throttle OnRenderObject() 3x.
        var cgType = mod.GetType("CookieGenerator");
        var cgStart = cgType?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
        var cgUpdate = cgType?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
        var cgOnRender = cgType?.Methods.FirstOrDefault(m => m.Name == "OnRenderObject" && m.HasBody);
        var cgTargetRtF = cgType?.Fields.FirstOrDefault(f => f.Name == "targetTexture");
        var cgLightF = cgType?.Fields.FirstOrDefault(f => f.Name == "theLight");
        var stripCookiesRef = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "ShouldStripCookies");
        var cgLightDef = coreAsm.MainModule.GetType("UnityEngine.Light");
        var cgLightSetCookie = cgLightDef?.Methods.FirstOrDefault(m => m.Name == "set_cookie" && m.Parameters.Count == 1);
        var rtDef = coreAsm.MainModule.GetType("UnityEngine.RenderTexture");
        var rtRelease = rtDef?.Methods.FirstOrDefault(m => m.Name == "Release" && m.Parameters.Count == 0);
        var rtCreate = rtDef?.Methods.FirstOrDefault(m => m.Name == "Create" && m.Parameters.Count == 0);
        var rtGetW = rtDef?.Methods.FirstOrDefault(m => m.Name == "get_width" && m.Parameters.Count == 0);
        var rtSetW = rtDef?.Methods.FirstOrDefault(m => m.Name == "set_width" && m.Parameters.Count == 1);
        var rtSetH = rtDef?.Methods.FirstOrDefault(m => m.Name == "set_height" && m.Parameters.Count == 1);
        if (cgStart != null && cgTargetRtF != null && isHighMethod != null &&
            rtRelease != null && rtCreate != null && rtGetW != null && rtSetW != null && rtSetH != null)
        {
            WidenShortBranches(cgStart.Body);
            var il18 = cgStart.Body.GetILProcessor();
            var first18 = cgStart.Body.Instructions[0];
            if (stripCookiesRef != null && cgLightF != null && cgLightSetCookie != null)
            {
                var cgNotLow = il18.Create(OpCodes.Call, isHighMethod);
                var cgDisable = il18.Create(OpCodes.Ldarg_0);
                il18.InsertBefore(first18, il18.Create(OpCodes.Call, stripCookiesRef));
                il18.InsertBefore(first18, il18.Create(OpCodes.Brfalse, cgNotLow));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgLightF));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldnull));
                il18.InsertBefore(first18, il18.Create(OpCodes.Call, objNeqRef));
                il18.InsertBefore(first18, il18.Create(OpCodes.Brfalse, cgDisable));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgLightF));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldnull));
                il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(cgLightSetCookie)));
                il18.InsertBefore(first18, cgDisable);
                il18.InsertBefore(first18, il18.Create(OpCodes.Ldc_I4_0));
                il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, behSetEnabledRef));
                il18.InsertBefore(first18, il18.Create(OpCodes.Ret));
                il18.InsertBefore(first18, cgNotLow);
            }
            else
            {
                il18.InsertBefore(first18, il18.Create(OpCodes.Call, isHighMethod));
            }
            il18.InsertBefore(first18, il18.Create(OpCodes.Brtrue, first18));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldnull));
            il18.InsertBefore(first18, il18.Create(OpCodes.Call, objNeqRef));
            il18.InsertBefore(first18, il18.Create(OpCodes.Brfalse, first18));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(rtGetW)));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldc_I4, 256));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ble, first18));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(rtRelease)));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldc_I4, 256));
            il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(rtSetW)));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldc_I4, 256));
            il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(rtSetH)));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldarg_0));
            il18.InsertBefore(first18, il18.Create(OpCodes.Ldfld, cgTargetRtF));
            il18.InsertBefore(first18, il18.Create(OpCodes.Callvirt, mod.ImportReference(rtCreate)));
            il18.InsertBefore(first18, il18.Create(OpCodes.Pop));
            WidenShortBranches(cgStart.Body);
            modified = true;
        }
        if (cgUpdate != null && stripCookiesRef != null)
        {
            WidenShortBranches(cgUpdate.Body);
            var il18u = cgUpdate.Body.GetILProcessor();
            var first18u = cgUpdate.Body.Instructions[0];
            il18u.InsertBefore(first18u, il18u.Create(OpCodes.Call, stripCookiesRef));
            il18u.InsertBefore(first18u, il18u.Create(OpCodes.Brfalse, first18u));
            il18u.InsertBefore(first18u, il18u.Create(OpCodes.Ret));
            WidenShortBranches(cgUpdate.Body);
            modified = true;
        }
        if (cgOnRender != null && isHighMethod != null && timeGetFrameCount != null)
        {
            var tfc18 = mod.ImportReference(timeGetFrameCount);
            WidenShortBranches(cgOnRender.Body);
            var il18r = cgOnRender.Body.GetILProcessor();
            var first18r = cgOnRender.Body.Instructions[0];
            if (stripCookiesRef != null)
            {
                il18r.InsertBefore(first18r, il18r.Create(OpCodes.Call, stripCookiesRef));
                il18r.InsertBefore(first18r, il18r.Create(OpCodes.Brfalse, first18r));
                il18r.InsertBefore(first18r, il18r.Create(OpCodes.Ret));
                // Insert non-low check right after Ret targeting original first18r
                var afterSc = il18r.Create(OpCodes.Call, isHighMethod);
                // Fix branch target of Brfalse above to jump to afterSc instead of skipping isHigh!
                cgOnRender.Body.Instructions[1].Operand = afterSc;
                il18r.InsertBefore(first18r, afterSc);
            }
            else
            {
                il18r.InsertBefore(first18r, il18r.Create(OpCodes.Call, isHighMethod));
            }
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Brtrue, first18r));
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Call, tfc18));
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Ldc_I4_3));
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Rem));
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Brfalse, first18r));
            il18r.InsertBefore(first18r, il18r.Create(OpCodes.Ret));
            WidenShortBranches(cgOnRender.Body);
            modified = true;
            Console.WriteLine("[DeathsDoorPatcher] Optimized CookieGenerator (disabled on low tier; 256x256 RT + 3x throttle on med)");
        }

        // 19) Redeemer Combat Focus Mode hooks (enter on startedFight=true, exit on real Redeemer OnDeath/OnDisable)
        var redType = mod.GetType("Redeemer");
        var enterRedM = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "EnterRedeemerFocus");
        var exitRedM = mod.GetType("DDPortRuntime")?.Methods.FirstOrDefault(m => m.Name == "ExitRedeemerFocus");
        var redCutsceneF = redType?.Fields.FirstOrDefault(f => f.Name == "cutsceneOnly");
        var redStartedF = redType?.Fields.FirstOrDefault(f => f.Name == "startedFight");
        if (redType != null && enterRedM != null && exitRedM != null && redCutsceneF != null && redStartedF != null)
        {
            var redUpd = redType.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            int enterHooks = 0;
            if (redUpd != null)
            {
                WidenShortBranches(redUpd.Body);
                var ril19 = redUpd.Body.GetILProcessor();
                for (int i = 0; i < redUpd.Body.Instructions.Count; i++)
                {
                    var ins = redUpd.Body.Instructions[i];
                    if (ins.OpCode == OpCodes.Stfld && ins.Operand is FieldReference fr &&
                        fr.Name == "startedFight" && fr.DeclaringType.FullName == "Redeemer")
                    {
                        ril19.InsertAfter(ins, ril19.Create(OpCodes.Call, enterRedM));
                        i++;
                        enterHooks++;
                    }
                }
                WidenShortBranches(redUpd.Body);
            }
            int exitHooks = 0;
            foreach (string rmName in new[] { "OnDeath", "OnDisable" })
            {
                var rm = redType.Methods.FirstOrDefault(m => m.Name == rmName && m.HasBody);
                if (rm == null) continue;
                WidenShortBranches(rm.Body);
                var ril19 = rm.Body.GetILProcessor();
                var rFirst = rm.Body.Instructions[0];
                ril19.InsertBefore(rFirst, ril19.Create(OpCodes.Ldarg_0));
                ril19.InsertBefore(rFirst, ril19.Create(OpCodes.Ldfld, redCutsceneF));
                ril19.InsertBefore(rFirst, ril19.Create(OpCodes.Brtrue, rFirst));
                ril19.InsertBefore(rFirst, ril19.Create(OpCodes.Call, exitRedM));
                WidenShortBranches(rm.Body);
                exitHooks++;
            }
            if (enterHooks > 0 || exitHooks > 0)
            {
                modified = true;
                Console.WriteLine($"[DeathsDoorPatcher] Hooked Redeemer focus mode ({enterHooks} enter, {exitHooks} exit)");
            }
        }

        // 20) Throttle RippleSpawner.FixedUpdate() (4x) & KillKey.Update() (8x when delay <= 0) on non-high tiers
        if (isHighMethod != null && timeGetFrameCount != null && objGetInstanceId != null)
        {
            var tfc20 = mod.ImportReference(timeGetFrameCount);
            var oid20 = mod.ImportReference(objGetInstanceId);
            var rsFix = mod.GetType("RippleSpawner")?.Methods.FirstOrDefault(m => m.Name == "FixedUpdate" && m.HasBody);
            if (rsFix != null)
            {
                WidenShortBranches(rsFix.Body);
                var il20 = rsFix.Body.GetILProcessor();
                var first20 = rsFix.Body.Instructions[0];
                il20.InsertBefore(first20, il20.Create(OpCodes.Call, isHighMethod));
                il20.InsertBefore(first20, il20.Create(OpCodes.Brtrue, first20));
                il20.InsertBefore(first20, il20.Create(OpCodes.Call, tfc20));
                il20.InsertBefore(first20, il20.Create(OpCodes.Ldarg_0));
                il20.InsertBefore(first20, il20.Create(OpCodes.Call, oid20));
                il20.InsertBefore(first20, il20.Create(OpCodes.Xor));
                il20.InsertBefore(first20, il20.Create(OpCodes.Ldc_I4_3));
                il20.InsertBefore(first20, il20.Create(OpCodes.And));
                il20.InsertBefore(first20, il20.Create(OpCodes.Brfalse, first20));
                il20.InsertBefore(first20, il20.Create(OpCodes.Ret));
                WidenShortBranches(rsFix.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled RippleSpawner.FixedUpdate() 4x on non-high tiers");
            }
            var kkType = mod.GetType("KillKey");
            var kkUpd = kkType?.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
            var kkDelayF = kkType?.Fields.FirstOrDefault(f => f.Name == "delay");
            if (kkUpd != null && kkDelayF != null)
            {
                WidenShortBranches(kkUpd.Body);
                var il20k = kkUpd.Body.GetILProcessor();
                var first20k = kkUpd.Body.Instructions[0];
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Call, isHighMethod));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Brtrue, first20k));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ldarg_0));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ldfld, kkDelayF));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ldc_R4, 0f));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Bgt, first20k));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Call, tfc20));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ldarg_0));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Call, oid20));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Xor));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ldc_I4_7));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.And));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Brfalse, first20k));
                il20k.InsertBefore(first20k, il20k.Create(OpCodes.Ret));
                WidenShortBranches(kkUpd.Body);
                modified = true;
                Console.WriteLine("[DeathsDoorPatcher] Throttled KillKey.Update() 8x (when delay <= 0) on non-high tiers");
            }
        }

        // 21) Forward-rendering stencil fix: closed ShortcutDoors call materialQueue(2000), which renders
        //     BEFORE InsideDoor_Mask (2450) & InsideDoor_Mask Reverse (2451) in Forward mode. Move to 2460.
        var sdClosed = mod.GetType("ShortcutDoor")?.Methods.FirstOrDefault(m => m.Name == "Anim_DoorClosed" && m.HasBody);
        if (sdClosed != null)
        {
            int qPatched = 0;
            var sdInstrs = sdClosed.Body.Instructions;
            for (int i = 1; i < sdInstrs.Count; i++)
            {
                if (sdInstrs[i].OpCode == OpCodes.Call &&
                    sdInstrs[i].Operand is MethodReference smr &&
                    smr.Name == "materialQueue" &&
                    smr.Parameters.Count == 1 &&
                    GetLdcI4Value(sdInstrs[i - 1]) == 2000)
                {
                    sdInstrs[i - 1].OpCode = OpCodes.Ldc_I4;
                    sdInstrs[i - 1].Operand = 2460;
                    qPatched++;
                }
            }
            if (qPatched > 0)
            {
                modified = true;
                Console.WriteLine($"[DeathsDoorPatcher] Updated ShortcutDoor.Anim_DoorClosed() materialQueue(2000 -> 2460) for Forward stencil order ({qPatched} site(s))");
            }
        }

        return modified;
    }

    /// <summary>
    /// Strip non-error UnityEngine.Debug.Log/LogWarning/LogFormat/LogWarningFormat calls across Assembly-CSharp.dll
    /// (preserving GameSceneManager for DD_DEBUG_LOG=1 diagnostics) and fold dead pure Box/String.Concat/Ldstr
    /// allocations right before the call so ForestSpirit and boss combat never allocate log strings.
    /// </summary>
    private static bool StripDebugLogCalls(ModuleDefinition mod)
    {
        var allTypes = new List<TypeDefinition>();
        CollectTypes(mod.Types, allTypes);
        int strippedCalls = 0;
        int foldedAlloc = 0;

        foreach (var type in allTypes)
        {
            if (type.Name == "GameSceneManager")
                continue;

            foreach (var m in type.Methods.Where(x => x.HasBody))
            {
                var body = m.Body;
                var instrs = body.Instructions;
                bool hasCandidate = false;
                for (int i = 0; i < instrs.Count; i++)
                {
                    if ((instrs[i].OpCode == OpCodes.Call || instrs[i].OpCode == OpCodes.Callvirt) &&
                        instrs[i].Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Debug" &&
                        (mr.Name == "Log" || mr.Name == "LogWarning" || mr.Name == "LogFormat" || mr.Name == "LogWarningFormat"))
                    {
                        hasCandidate = true;
                        break;
                    }
                }
                if (!hasCandidate) continue;

                WidenShortBranches(body);
                var protectedSet = new HashSet<Instruction>();
                foreach (var ins in instrs)
                {
                    if (ins.Operand is Instruction target)
                        protectedSet.Add(target);
                    else if (ins.Operand is Instruction[] targets)
                    {
                        foreach (var t in targets) protectedSet.Add(t);
                    }
                }
                foreach (var eh in body.ExceptionHandlers)
                {
                    if (eh.TryStart != null) protectedSet.Add(eh.TryStart);
                    if (eh.TryEnd != null) protectedSet.Add(eh.TryEnd);
                    if (eh.HandlerStart != null) protectedSet.Add(eh.HandlerStart);
                    if (eh.HandlerEnd != null) protectedSet.Add(eh.HandlerEnd);
                    if (eh.FilterStart != null) protectedSet.Add(eh.FilterStart);
                }

                var il = body.GetILProcessor();
                for (int i = 0; i < instrs.Count; i++)
                {
                    var ins = instrs[i];
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Debug" &&
                        (mr.Name == "Log" || mr.Name == "LogWarning" || mr.Name == "LogFormat" || mr.Name == "LogWarningFormat"))
                    {
                        int argc = mr.Parameters.Count;
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        for (int p = 1; p < argc; p++)
                        {
                            il.InsertAfter(ins, il.Create(OpCodes.Pop));
                            i++;
                        }
                        strippedCalls++;
                    }
                }

                // Safe backward peephole: fold dead pure String.Concat(2..4), Box, and Ldstr immediately feeding a Pop
                bool changed = true;
                while (changed)
                {
                    changed = false;
                    for (int i = 1; i < instrs.Count; i++)
                    {
                        var popIns = instrs[i];
                        if (popIns.OpCode != OpCodes.Pop || protectedSet.Contains(popIns))
                            continue;
                        int prevIdx = i - 1;
                        while (prevIdx >= 0 && instrs[prevIdx].OpCode == OpCodes.Nop)
                            prevIdx--;
                        if (prevIdx < 0) continue;
                        var prev = instrs[prevIdx];
                        if (protectedSet.Contains(prev)) continue;

                        if (prev.OpCode == OpCodes.Ldstr)
                        {
                            prev.OpCode = OpCodes.Nop;
                            prev.Operand = null;
                            popIns.OpCode = OpCodes.Nop;
                            popIns.Operand = null;
                            changed = true;
                        }
                        else if (prev.OpCode == OpCodes.Box)
                        {
                            prev.OpCode = OpCodes.Nop;
                            prev.Operand = null;
                            foldedAlloc++;
                            changed = true;
                        }
                        else if (prev.OpCode == OpCodes.Call &&
                                 prev.Operand is MethodReference cmr &&
                                 cmr.DeclaringType.FullName == "System.String" &&
                                 cmr.Name == "Concat" &&
                                 cmr.Parameters.Count >= 2 && cmr.Parameters.Count <= 4 &&
                                 cmr.Parameters.All(p => !p.ParameterType.IsArray))
                        {
                            int nArgs = cmr.Parameters.Count;
                            prev.OpCode = OpCodes.Pop;
                            prev.Operand = null;
                            for (int p = 2; p < nArgs; p++)
                                il.InsertAfter(prev, il.Create(OpCodes.Pop));
                            foldedAlloc++;
                            changed = true;
                            break;
                        }
                    }
                }
                WidenShortBranches(body);
            }
        }

        Console.WriteLine($"[DeathsDoorPatcher] Stripped {strippedCalls} Debug.Log/Warning calls ({foldedAlloc} Box/String.Concat allocations folded)");
        return strippedCalls > 0;
    }

    /// <summary>
    /// 5) Unity.TextMeshPro.dll: auto-scale TMP_SpriteAsset glyphRect coordinates when spriteSheet was
    ///    downscaled (e.g. 0.5x control_icon_* atlases) so button prompts render crisp, aligned icons.
    /// </summary>
    private static void PatchTextMeshPro(string managedDir)
    {
        string tmpPath = Path.Combine(managedDir, "Unity.TextMeshPro.dll");
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        string tcPath = Path.Combine(managedDir, "UnityEngine.TextCoreModule.dll");
        if (!File.Exists(tmpPath) || !File.Exists(corePath) || !File.Exists(tcPath))
            return;

        using var coreAsm = ReadAssembly(corePath, managedDir);
        using var tcAsm = ReadAssembly(tcPath, managedDir);
        using var tmpAsm = ReadAssembly(tmpPath, managedDir);
        var mod = tmpAsm.MainModule;

        var saType = mod.GetType("TMPro.TMP_SpriteAsset");
        var sgType = mod.GetType("TMPro.TMP_SpriteGlyph");
        if (saType == null || sgType == null) return;

        var sheetField = saType.Fields.FirstOrDefault(f => f.Name == "spriteSheet");
        var glyphListField = saType.Fields.FirstOrDefault(f => f.Name == "m_SpriteGlyphTable");
        var updLookup = saType.Methods.FirstOrDefault(m => m.Name == "UpdateLookupTables" && m.HasBody);
        var awakeMethod = saType.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
        if (sheetField == null || glyphListField == null || updLookup == null) return;

        // Grab closed generic List<TMP_SpriteGlyph>.get_Count() and get_Item(int) straight from UpdateLookupTables
        MethodReference listGetCount = null;
        MethodReference listGetItem = null;
        foreach (var ins in updLookup.Body.Instructions)
        {
            if (ins.Operand is MethodReference mr &&
                mr.DeclaringType.FullName.Contains("TMP_SpriteGlyph") &&
                mr.DeclaringType.Name.StartsWith("List`1"))
            {
                if (mr.Name == "get_Count" && mr.Parameters.Count == 0) listGetCount = mr;
                else if (mr.Name == "get_Item" && mr.Parameters.Count == 1) listGetItem = mr;
            }
        }
        if (listGetCount == null || listGetItem == null) return;

        var objEqRef = mod.ImportReference(coreAsm.MainModule.GetType("UnityEngine.Object")
            .Methods.First(m => m.Name == "op_Equality" && m.Parameters.Count == 2));
        var texDef = coreAsm.MainModule.GetType("UnityEngine.Texture");
        var texGetW = mod.ImportReference(texDef.Methods.First(m => m.Name == "get_width" && m.Parameters.Count == 0));
        var texGetH = mod.ImportReference(texDef.Methods.First(m => m.Name == "get_height" && m.Parameters.Count == 0));
        var glyphDef = tcAsm.MainModule.GetType("UnityEngine.TextCore.Glyph");
        var glyphGetRect = mod.ImportReference(glyphDef.Methods.First(m => m.Name == "get_glyphRect" && m.Parameters.Count == 0));
        var glyphSetRect = mod.ImportReference(glyphDef.Methods.First(m => m.Name == "set_glyphRect" && m.Parameters.Count == 1));
        var grDef = tcAsm.MainModule.GetType("UnityEngine.TextCore.GlyphRect");
        var grRef = mod.ImportReference(grDef);
        var grGetX = mod.ImportReference(grDef.Methods.First(m => m.Name == "get_x" && m.Parameters.Count == 0));
        var grGetY = mod.ImportReference(grDef.Methods.First(m => m.Name == "get_y" && m.Parameters.Count == 0));
        var grGetW = mod.ImportReference(grDef.Methods.First(m => m.Name == "get_width" && m.Parameters.Count == 0));
        var grGetH = mod.ImportReference(grDef.Methods.First(m => m.Name == "get_height" && m.Parameters.Count == 0));
        var grCtor = mod.ImportReference(grDef.Methods.First(m => m.Name == ".ctor" && m.Parameters.Count == 4));

        var existing = saType.Methods.FirstOrDefault(m => m.Name == "NormalizeScaledGlyphRects");
        if (existing != null) saType.Methods.Remove(existing);

        var norm = new MethodDefinition(
            "NormalizeScaledGlyphRects",
            MethodAttributes.Private | MethodAttributes.HideBySig,
            mod.TypeSystem.Void);
        norm.Body.InitLocals = true;
        var vW = new VariableDefinition(mod.TypeSystem.Int32);
        var vH = new VariableDefinition(mod.TypeSystem.Int32);
        var vCnt = new VariableDefinition(mod.TypeSystem.Int32);
        var vMaxX = new VariableDefinition(mod.TypeSystem.Int32);
        var vMaxY = new VariableDefinition(mod.TypeSystem.Int32);
        var vI = new VariableDefinition(mod.TypeSystem.Int32);
        var vG = new VariableDefinition(sgType);
        var vGr = new VariableDefinition(grRef);
        var vTmp = new VariableDefinition(mod.TypeSystem.Int32);
        var vDiv = new VariableDefinition(mod.TypeSystem.Int32);
        var vDivY = new VariableDefinition(mod.TypeSystem.Int32);
        norm.Body.Variables.Add(vW);
        norm.Body.Variables.Add(vH);
        norm.Body.Variables.Add(vCnt);
        norm.Body.Variables.Add(vMaxX);
        norm.Body.Variables.Add(vMaxY);
        norm.Body.Variables.Add(vI);
        norm.Body.Variables.Add(vG);
        norm.Body.Variables.Add(vGr);
        norm.Body.Variables.Add(vTmp);
        norm.Body.Variables.Add(vDiv);
        norm.Body.Variables.Add(vDivY);

        var il = norm.Body.GetILProcessor();
        var lblRet = il.Create(OpCodes.Ret);

        // if (spriteSheet == null || m_SpriteGlyphTable == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sheetField);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, objEqRef);
        il.Emit(OpCodes.Brtrue, lblRet);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, glyphListField);
        il.Emit(OpCodes.Brfalse, lblRet);

        // w = spriteSheet.width; h = spriteSheet.height; if (w <= 0 || h <= 0) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sheetField);
        il.Emit(OpCodes.Callvirt, texGetW);
        il.Emit(OpCodes.Stloc, vW);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sheetField);
        il.Emit(OpCodes.Callvirt, texGetH);
        il.Emit(OpCodes.Stloc, vH);
        il.Emit(OpCodes.Ldloc, vW);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, lblRet);
        il.Emit(OpCodes.Ldloc, vH);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, lblRet);

        // cnt = m_SpriteGlyphTable.Count; if (cnt <= 0) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, glyphListField);
        il.Emit(OpCodes.Callvirt, listGetCount);
        il.Emit(OpCodes.Stloc, vCnt);
        il.Emit(OpCodes.Ldloc, vCnt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble, lblRet);

        // Pass 1: find maxX and maxY
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vMaxX);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vMaxY);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        var p1Cond = il.Create(OpCodes.Ldloc, vI);
        var p1Next = il.Create(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Br, p1Cond);

        var p1Body = il.Create(OpCodes.Ldarg_0);
        var p1ChkY = il.Create(OpCodes.Ldloca, vGr);
        il.Append(p1Body);
        il.Emit(OpCodes.Ldfld, glyphListField);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, listGetItem);
        il.Emit(OpCodes.Stloc, vG);
        il.Emit(OpCodes.Ldloc, vG);
        il.Emit(OpCodes.Brfalse, p1Next);
        il.Emit(OpCodes.Ldloc, vG);
        il.Emit(OpCodes.Callvirt, glyphGetRect);
        il.Emit(OpCodes.Stloc, vGr);

        // tmp = gr.x + gr.width; if (tmp > maxX) maxX = tmp;
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetX);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetW);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldloc, vTmp);
        il.Emit(OpCodes.Ldloc, vMaxX);
        il.Emit(OpCodes.Ble, p1ChkY);
        il.Emit(OpCodes.Ldloc, vTmp);
        il.Emit(OpCodes.Stloc, vMaxX);

        // tmp = gr.y + gr.height; if (tmp > maxY) maxY = tmp;
        il.Append(p1ChkY);
        il.Emit(OpCodes.Call, grGetY);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetH);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vTmp);
        il.Emit(OpCodes.Ldloc, vTmp);
        il.Emit(OpCodes.Ldloc, vMaxY);
        il.Emit(OpCodes.Ble, p1Next);
        il.Emit(OpCodes.Ldloc, vTmp);
        il.Emit(OpCodes.Stloc, vMaxY);

        il.Append(p1Next);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(p1Cond);
        il.Emit(OpCodes.Ldloc, vCnt);
        il.Emit(OpCodes.Blt, p1Body);

        // divX = (maxX + w / 2) / w; divY = (maxY + h / 2) / h; div = max(divX, divY); if (div < 2) return;
        il.Emit(OpCodes.Ldloc, vMaxX);
        il.Emit(OpCodes.Ldloc, vW);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vW);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vDiv);

        il.Emit(OpCodes.Ldloc, vMaxY);
        il.Emit(OpCodes.Ldloc, vH);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, vH);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Stloc, vDivY);

        var lblCheckDiv = il.Create(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Ldloc, vDivY);
        il.Emit(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Ble, lblCheckDiv);
        il.Emit(OpCodes.Ldloc, vDivY);
        il.Emit(OpCodes.Stloc, vDiv);

        il.Append(lblCheckDiv);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Blt, lblRet);

        // Pass 2: divide each glyphRect by div
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, vI);
        var p2Cond = il.Create(OpCodes.Ldloc, vI);
        var p2Next = il.Create(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Br, p2Cond);

        var p2Body = il.Create(OpCodes.Ldarg_0);
        il.Append(p2Body);
        il.Emit(OpCodes.Ldfld, glyphListField);
        il.Emit(OpCodes.Ldloc, vI);
        il.Emit(OpCodes.Callvirt, listGetItem);
        il.Emit(OpCodes.Stloc, vG);
        il.Emit(OpCodes.Ldloc, vG);
        il.Emit(OpCodes.Brfalse, p2Next);
        il.Emit(OpCodes.Ldloc, vG);
        il.Emit(OpCodes.Callvirt, glyphGetRect);
        il.Emit(OpCodes.Stloc, vGr);
        il.Emit(OpCodes.Ldloc, vG);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetX);
        il.Emit(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetY);
        il.Emit(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetW);
        il.Emit(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Ldloca, vGr);
        il.Emit(OpCodes.Call, grGetH);
        il.Emit(OpCodes.Ldloc, vDiv);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Newobj, grCtor);
        il.Emit(OpCodes.Callvirt, glyphSetRect);

        il.Append(p2Next);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, vI);
        il.Append(p2Cond);
        il.Emit(OpCodes.Ldloc, vCnt);
        il.Emit(OpCodes.Blt, p2Body);

        il.Append(lblRet);
        WidenShortBranches(norm.Body);
        saType.Methods.Add(norm);

        foreach (var target in new[] { awakeMethod, updLookup }.Where(x => x != null))
        {
            WidenShortBranches(target.Body);
            var til = target.Body.GetILProcessor();
            foreach (var ret in target.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
            {
                ret.OpCode = OpCodes.Ldarg_0;
                til.InsertAfter(ret, til.Create(OpCodes.Ret));
                til.InsertAfter(ret, til.Create(OpCodes.Call, norm));
            }
            WidenShortBranches(target.Body);
        }

        SaveAssembly(tmpAsm, tmpPath);
        Console.WriteLine("[DeathsDoorPatcher] Patched TMP_SpriteAsset.{Awake,UpdateLookupTables} to auto-scale glyphRect on downscaled icon atlases");
    }
}
