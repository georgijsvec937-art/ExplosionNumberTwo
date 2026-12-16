// Texture roles supplied by Studio's glTF exporter; applies only to its own bundles.
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public sealed class StudioModelMaterials : AssetPostprocessor
{
    [Serializable] class TextureRole { public string role, file; }
    [Serializable] class Entry { public string name; public float metallic, roughness, normalScale, specular; public bool authored, vertexColor, doubleSided, occlusion; public float[] tint; public TextureRole[] textures; }
    [Serializable] class Manifest { public int schema; public bool preserveRig; public Entry[] materials; }

    static Manifest Read(string folder) {
        if (!Directory.Exists(folder)) return null;
        var files = Directory.GetFiles(folder, "*.studio-materials.json");
        if (files.Length != 1) return null;
        try {
            var data = JsonUtility.FromJson<Manifest>(File.ReadAllText(files[0]));
            if (data == null || data.schema != 1 || data.materials == null) return null;
            foreach (var m in data.materials) {
                if (m == null || m.textures == null) return null;
                foreach (var t in m.textures)
                    if (t == null || String.IsNullOrEmpty(t.file) || t.file != Path.GetFileName(t.file) || t.file.Contains("\\")) return null;
            }
            return data;
        } catch (Exception) { return null; }
    }
    void OnPreprocessTexture() {
        string folder = Path.GetDirectoryName(assetPath).Replace('\\','/');
        if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        foreach (var file in Directory.GetFiles(folder, "*.studio-materials.json"))
            context.DependsOnSourceAsset(file.Replace('\\','/'));
        var data = Read(folder);
        if (data == null) return;
        foreach (var m in data.materials) foreach (var t in m.textures) {
            if (t.file != Path.GetFileName(assetPath)) continue;
            var importer = (TextureImporter)assetImporter;
            if (data.preserveRig && m.authored) {
                importer.maxTextureSize = Math.Max(4096, importer.maxTextureSize);
                importer.textureCompression = TextureImporterCompression.Uncompressed;
            }
            if (t.role == "normal") { importer.textureType = TextureImporterType.NormalMap; importer.sRGBTexture = false; }
            else if (t.role == "metallic" || t.role == "packed") importer.sRGBTexture = false;
            else if (t.role == "albedo") importer.sRGBTexture = true;
        }
    }
    void OnPreprocessModel() {
        string folder = Path.GetDirectoryName(assetPath).Replace('\\','/');
        var data = Read(folder);
        if (data == null) return;
        if (data.preserveRig) {
            var importer = (ModelImporter)assetImporter;
            importer.animationCompression = ModelImporterAnimationCompression.Off;
            importer.importNormals = ModelImporterNormals.Import;
            importer.importTangents = ModelImporterTangents.Import;
            importer.meshCompression = ModelImporterMeshCompression.Off;
            importer.skinWeights = ModelImporterSkinWeights.Custom;
            importer.maxBonesPerVertex = Math.Max(4, importer.maxBonesPerVertex);
            importer.minBoneWeight = 0;
        }
        if (File.Exists(ShaderPath)) context.DependsOnArtifact(ShaderPath);
        foreach (var file in Directory.GetFiles(folder, "*.studio-materials.json")) context.DependsOnSourceAsset(file.Replace('\\','/'));
        foreach (var m in data.materials) foreach (var t in m.textures) context.DependsOnArtifact(folder+"/"+t.file);
    }
    const string ShaderPath = "Assets/StudioChat/Shaders/StudioModelPBR.shader";

    void OnPostprocessModel(GameObject model) {
        // ImportViaMaterialDescription bypasses OnPostprocessMaterial. The model
        // callback handles both material import modes after materials exist.
        foreach (var renderer in model.GetComponentsInChildren<Renderer>())
            foreach (var material in renderer.sharedMaterials) if (material) Apply(material);
    }
    void Apply(Material material) {
        string folder = Path.GetDirectoryName(assetPath).Replace('\\','/');
        var data = Read(folder);
        if (data == null) return;
        foreach (var m in data.materials) {
            if (m.name != material.name) continue;
            if (m.authored && m.tint != null && m.tint.Length == 4 &&
                UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline == null) {
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath);
                if (shader && shader.isSupported) {
                    material.shader = shader;
                    material.SetVector("_Tint", new Vector4(m.tint[0],m.tint[1],m.tint[2],m.tint[3]));
                    material.SetVector("_Factors", new Vector4(m.metallic,m.roughness,m.normalScale,m.vertexColor?1:0));
                    material.SetFloat("_Spec",m.specular);
                    material.SetFloat("_Cull",m.doubleSided?0:2);
                    material.SetFloat("_Occlusion",m.occlusion?1:0);
                    foreach(var t in m.textures) {
                        string slot = t.role == "normal" ? "_NormalMap" : t.role == "albedo" ? "_MainTex" : t.role == "packed" ? "_Packed" : null;
                        if(slot != null) material.SetTexture(slot,AssetDatabase.LoadAssetAtPath<Texture2D>(folder+"/"+t.file));
                    }
                    return;
                }
            }
            // Standard is present in Unity's built-in renderer and remains usable
            // in the Studio preview. Do not force a pipeline/shader in the game.
            bool urp = material.HasProperty("_BaseMap");
            if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", m.metallic);
            if (material.HasProperty("_Glossiness")) material.SetFloat("_Glossiness", 1f-m.roughness);
            if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 1f-m.roughness);
            foreach (var t in m.textures) {
                var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(folder + "/" + t.file);
                if (!texture) continue;
                string property = t.role == "albedo" ? (urp ? "_BaseMap" : "_MainTex") : t.role == "normal" ? "_BumpMap" : t.role == "metallic" ? "_MetallicGlossMap" : null;
                if (property == null || !material.HasProperty(property)) continue;
                material.SetTexture(property, texture);
                if (t.role == "normal") material.EnableKeyword("_NORMALMAP");
                if (t.role == "metallic") {
                    if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 1f);
                    material.EnableKeyword(urp ? "_METALLICSPECGLOSSMAP" : "_METALLICGLOSSMAP");
                    if (material.HasProperty("_GlossMapScale")) material.SetFloat("_GlossMapScale", 1f);
                    if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", 1f);
                }
            }
        }
    }
}
