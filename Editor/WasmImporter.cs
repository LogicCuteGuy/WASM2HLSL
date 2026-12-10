using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace LogicCuteGuy.Wasm2Hlsl
{
    /// <summary>
    /// Imports a .wasm as one asset. Per exported function it contains, as sub-assets:
    /// a Blit shader "WASM/Name/export", a material and an R32_SINT render texture (all named after the export),
    /// plus one "rom" texture holding the module's big .rodata (constant tables), already set on every material.
    /// No files are written next to the .wasm.
    /// </summary>
    [ScriptedImporter(11, "wasm")]
    public class WasmImporter : ScriptedImporter
    {
        [Tooltip("Calls per Run() = width x height, for functions whose source has no @size tag.")]
        public int width = 256;
        public int height = 256;
        [Tooltip("Read back the trap flag (unreachable, divide by zero, runaway loop) for every function; @traps in source turns it on per function. Costs one more set of rows.")]
        public bool detectTraps;
        [Tooltip("Source file or folder (Rust, C/C++, Zig, AssemblyScript, TinyGo) to read argument names and docs from. Empty = the .wasm's folder and its src/.")]
        public string sourcePath = "";
        [Tooltip("Constant data (.rodata: static/const tables) at least this big is read from a texture instead of GPU registers, " +
                 "so it doesn't count toward the 64000-byte memory limit. 0 = keep everything in registers.")]
        public int romMinBytes = 1024;
        [Tooltip("Per-export size, traps, argument names and docs baked from the source (Bake from source). When set, the import uses " +
                 "these and never reads the source, so the .wasm can ship without it.")]
        public BakedFn[] baked = new BakedFn[0];

        /// <summary>What the source said about one export, stored in the import settings (.meta).</summary>
        [Serializable]
        public class BakedFn
        {
            public string export;
            public string[] paramNames = new string[0];
            public string doc = "";
            public int width, height, count;
            public bool traps;
        }

        /// <summary>The source's answers per export: the baked table when there is one, else the source files.</summary>
        public System.Collections.Generic.Dictionary<string, SourceFn> Names(string assetPath)
        {
            if (baked == null || baked.Length == 0) return SourceNames.Find(assetPath, sourcePath);
            var d = new System.Collections.Generic.Dictionary<string, SourceFn>();
            foreach (var b in baked)
                if (!string.IsNullOrEmpty(b.export))
                    d[b.export] = new SourceFn { Params = b.paramNames ?? new string[0], Doc = b.doc ?? "", Width = b.width, Height = b.height, Count = b.count, Traps = b.traps, File = "(baked)" };
            return d;
        }

        /// <summary>
        /// Bakes what the source says about every export of the .wasm at <paramref name="wasmPath"/> (size, traps, argument names,
        /// docs) into its import settings and reimports it; afterwards the source is no longer needed. Returns how many exports
        /// the source described (0 = no source found: nothing baked).
        /// </summary>
        public static int Bake(string wasmPath)
        {
            var importer = AssetImporter.GetAtPath(wasmPath) as WasmImporter;
            if (importer == null) throw new ArgumentException(wasmPath + " is not imported by WASM2HLSL");
            var module = WasmModule.Parse(File.ReadAllBytes(wasmPath));
            var names = SourceNames.Find(wasmPath, importer.sourcePath);
            var list = new System.Collections.Generic.List<BakedFn>();
            foreach (var export in module.FuncExports.Keys)
            {
                if (!names.TryGetValue(export, out var fn)) continue;
                list.Add(new BakedFn { export = export, paramNames = fn.Params ?? new string[0], doc = fn.Doc ?? "", width = fn.Width, height = fn.Height, count = fn.Count, traps = fn.Traps });
            }
            if (list.Count == 0) return 0;
            var arr = list.ToArray();
            if (importer.baked != null && JsonUtility.ToJson(new BakeList { items = arr }) == JsonUtility.ToJson(new BakeList { items = importer.baked })) return arr.Length; // unchanged: no reimport
            importer.baked = arr;
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
            return list.Count;
        }

        [Serializable] class BakeList { public BakedFn[] items; }

        /// <summary>Drops the baked table: the import reads the source again.</summary>
        public static void ClearBake(string wasmPath)
        {
            var importer = AssetImporter.GetAtPath(wasmPath) as WasmImporter;
            if (importer == null || importer.baked == null || importer.baked.Length == 0) return;
            importer.baked = new BakedFn[0];
            EditorUtility.SetDirty(importer);
            importer.SaveAndReimport();
        }

        const string LibMarker = "__WASM_LIBRARY__";
        const string IconPath = "Packages/com.logiccuteguy.wasm2hlsl/Editor/Icons/WasmIcon.png";

        public override void OnImportAsset(AssetImportContext ctx)
        {
            string name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            var summary = new System.Text.StringBuilder();
            try
            {
                var module = WasmModule.Parse(File.ReadAllBytes(ctx.assetPath));
                module.MinRomBytes = (uint)Mathf.Max(romMinBytes, 0);
                string lib = WasmToHlsl.TranslateLibrary(module, name + ".wasm");
                var romBytes = WasmToHlsl.RomBytes(module, out int romW, out int romH);
                Texture2D rom = null;
                if (romBytes != null)
                {
                    rom = new Texture2D(romW, romH, TextureFormat.RGBA32, false, true) { name = "rom", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
                    rom.LoadRawTextureData(romBytes);
                    rom.Apply(false, false); // stays readable so the importer can serialize it
                    ctx.AddObjectToAsset("rom", rom);
                }
                var names = Names(ctx.assetPath);
                if (baked == null || baked.Length == 0) DependOnSources(ctx); // baked: the source may be gone
                foreach (var export in module.FuncExports.Keys)
                {
                    var ft = module.TypeOfFunc(module.FuncExports[export]);
                    names.TryGetValue(export, out var fn);
                    var paramNames = ft.Params.Select((_, i) => SourceNames.ParamName(fn, i, ft.Params.Length)).ToArray();
                    string src;
                    try { src = WasmToHlsl.GenerateShader(module, export, $"WASM/{name}/{export}", LibMarker, paramNames).Replace($"#include \"{LibMarker}\"", lib); }
                    catch (WasmTranslateException e) { ctx.LogImportWarning($"[WASM2HLSL] {ctx.assetPath}: skipped {e.Message}"); continue; } // e.g. v128 in the signature
                    var shader = ShaderUtil.CreateShaderAsset(ctx, src, false);
                    shader.name = $"WASM/{name}/{export}";
                    ctx.AddObjectToAsset(export + ".shader", shader);

                    // R32 is the only int format AsyncGPUReadback reads, so hi / trap go in extra planes of rows below lo.
                    var (w, h, traps, _) = Shape(fn);
                    int hiPlane = ft.Results.Length == 1 && ft.Results[0] == WasmType.I64 ? 1 : 0;
                    int trapPlane = traps ? 1 + hiPlane : 0;
                    int planes = 1 + hiPlane + (traps ? 1 : 0);
                    int rows = Mathf.Clamp(h, 1, 16384 / planes);
                    if (rows < h) ctx.LogImportWarning($"[WASM2HLSL] {export}: {w}x{h} calls do not fit a 16384-row texture with {planes} planes; using {w}x{rows}.");

                    var mat = new Material(shader) { name = export };
                    mat.SetInteger("_WasmPlaneRows", rows);
                    mat.SetInteger("_WasmHiPlane", hiPlane);
                    mat.SetInteger("_WasmTrapPlane", trapPlane);
                    if (rom != null) mat.SetTexture("_WasmRom", rom);
                    ctx.AddObjectToAsset(export + ".mat", mat);

                    var rt = new RenderTexture(w, rows * planes, 0, GraphicsFormat.R32_SInt)
                        { name = export, filterMode = FilterMode.Point };
                    ctx.AddObjectToAsset(export + ".rt", rt);

                    if (!string.IsNullOrEmpty(fn?.Doc)) summary.AppendLine("// " + fn.Doc.Replace("\n", "\n// "));
                    summary.AppendLine($"{export}({string.Join(", ", ft.Params.Select((t, i) => paramNames[i] + ": " + t))}) -> {(ft.Results.Length == 0 ? "void" : ft.Results[0].ToString())}"
                        + $"  [{w}x{rows}{(traps ? ", traps" : "")}]");
                }
                if (module.FuncExports.Count == 0) ctx.LogImportWarning($"{ctx.assetPath} exports no functions.");
                summary.AppendLine($"GPU memory per call: {WasmToHlsl.MemoryBytes(module)} bytes");
                if (rom != null) summary.AppendLine($"Constant data in the rom texture: {WasmToHlsl.RomByteCount(module)} bytes ({romW}x{romH})");
            }
            catch (Exception e)
            {
                ctx.LogImportError($"[WASM2HLSL] {ctx.assetPath}: {e.Message}");
                summary.AppendLine("Import failed: " + e.Message);
            }

            // Main object is a text summary: Unity renames the main object to the file name, the export assets keep theirs.
            var main = new TextAsset(summary.ToString()) { name = name };
            ctx.DependsOnSourceAsset(IconPath);
            ctx.AddObjectToAsset("summary", main, AssetDatabase.LoadAssetAtPath<Texture2D>(IconPath));
            ctx.SetMainObject(main);
        }

        /// <summary>
        /// Calls per Run() and trap check of one export: "@size WxH" or "@size N" (N calls, wrapped at 16384 per row)
        /// and "@traps" in the source comment win over the importer's defaults.
        /// </summary>
        public (int width, int height, bool traps, bool sizeFromSource) Shape(SourceFn fn)
        {
            bool traps = detectTraps || (fn?.Traps ?? false);
            if (fn != null && fn.Width > 0 && fn.Height > 0) return (Mathf.Min(fn.Width, 16384), fn.Height, traps, true);
            if (fn != null && fn.Count > 0)
            {
                int w = Mathf.Min(fn.Count, 16384);
                return (w, (fn.Count + w - 1) / w, traps, true);
            }
            return (Mathf.Clamp(width, 1, 16384), Mathf.Max(height, 1), traps, false);
        }

        /// <summary>Reimport when a source file inside the project changes (names are read from it).</summary>
        void DependOnSources(AssetImportContext ctx)
        {
            string dir = string.IsNullOrEmpty(sourcePath) ? Path.GetDirectoryName(ctx.assetPath) : sourcePath;
            var files = File.Exists(dir) ? new[] { dir }
                : Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : new string[0];
            foreach (string f in files.Select(f => f.Replace('\\', '/')))
                // Only project assets can be dependencies; a source outside the project needs a manual Reimport.
                if (SourceNames.IsSource(f) && !f.Contains("/target/") && (f.StartsWith("Assets/") || f.StartsWith("Packages/")))
                    ctx.DependsOnSourceAsset(f);
        }
    }

    [CustomEditor(typeof(WasmImporter))]
    public class WasmImporterEditor : ScriptedImporterEditor
    {
        public override void OnInspectorGUI()
        {
            var importer = (WasmImporter)target;
            WasmEditorLook.Header(Path.GetFileName(importer.assetPath), "WebAssembly \u2192 HLSL  \u00B7  drag into the Hierarchy to run it", WasmEditorLook.WasmIcon);

            serializedObject.Update();
            WasmEditorLook.Section("Defaults (functions without @size / @traps)");
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(WasmImporter.width)));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(WasmImporter.height)));
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(WasmImporter.detectTraps)), new GUIContent("Trap Check"));
            WasmEditorLook.Section("Memory");
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(WasmImporter.romMinBytes)), new GUIContent("Texture Constants From (bytes)"));
            WasmEditorLook.Section("Source");
            EditorGUILayout.PropertyField(serializedObject.FindProperty(nameof(WasmImporter.sourcePath)));
            serializedObject.ApplyModifiedProperties();
            ApplyRevertGUI();

            WasmEditorLook.Section("Baked (ship the .wasm without its source)");
            int n = importer.baked?.Length ?? 0;
            EditorGUILayout.LabelField(n == 0 ? "Not baked: names and @size come from the source at every import."
                : n + " export(s) baked: " + string.Join(", ", importer.baked.Select(b => b.export + (b.width > 0 ? $" {b.width}x{b.height}" : b.count > 0 ? $" {b.count}" : ""))), EditorStyles.wordWrappedMiniLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Bake from source"))
                {
                    int got = WasmImporter.Bake(importer.assetPath);
                    if (got == 0) EditorUtility.DisplayDialog("WASM2HLSL", "No source describes this .wasm's exports: set Source Path first.", "OK");
                    GUIUtility.ExitGUI();
                }
                using (new EditorGUI.DisabledScope(n == 0))
                    if (GUILayout.Button("Clear")) { WasmImporter.ClearBake(importer.assetPath); GUIUtility.ExitGUI(); }
            }

            WasmEditorLook.Footer();
        }
    }
}
