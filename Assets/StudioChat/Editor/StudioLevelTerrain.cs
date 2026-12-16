using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LocalStudio.Chat
{
    public static partial class StudioLevelBuilder
    {
        static float RoadDistance(Vector2 point, StudioLevelPlan plan)
        {
            float distance = float.MaxValue;
            foreach (var cell in plan.roads)
                distance = Mathf.Min(distance, Vector2.Distance(point, new Vector2(cell.x * plan.cell_size, cell.z * plan.cell_size)));
            return distance;
        }

        static TerrainLayer Layer(string folder, string name, Color color, Texture2D texture = null)
        {
            if (texture == null)
            {
                texture = new Texture2D(2, 2);
                texture.SetPixels(new[] { color, color, color, color }); texture.Apply();
                AssetDatabase.CreateAsset(texture, folder + "/" + name + "Texture.asset");
            }
            var layer = new TerrainLayer { diffuseTexture = texture, tileSize = new Vector2(8, 8), smoothness = 0,
                metallic = 0, specular = Color.black };
            AssetDatabase.CreateAsset(layer, folder + "/" + name + ".terrainlayer");
            return layer;
        }

        static void BuildTerrain(StudioLevelPlan plan, Scene scene, Transform parent, GameObject floor, string folder,
            StudioLevelReport report)
        {
            const int resolution = 129;
            float size = plan.terrain_width * plan.cell_size, offset = plan.cell_size * .5f;
            var data = new TerrainData { heightmapResolution = resolution, alphamapResolution = 128,
                size = new Vector3(size, Mathf.Max(1, plan.height_scale), size) };
            var heights = new float[resolution, resolution];
            var random = new System.Random(plan.seed);
            float noiseX = (float)random.NextDouble() * 1000, noiseZ = (float)random.NextDouble() * 1000;
            for (int z = 0; z < resolution; z++)
            for (int x = 0; x < resolution; x++)
            {
                var point = new Vector2(x * size / (resolution - 1) - offset, z * size / (resolution - 1) - offset);
                float distance = RoadDistance(point, plan);
                float blend = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(plan.cell_size * 1.25f, plan.cell_size * 2.2f, distance));
                heights[z, x] = Mathf.PerlinNoise(point.x * .045f + noiseX, point.y * .045f + noiseZ) * .8f * blend;
            }
            data.SetHeights(0, 0, heights);
            using (var memory = new MemoryStream())
            using (var writer = new BinaryWriter(memory))
            {
                foreach (float value in data.GetHeights(0, 0, resolution, resolution)) writer.Write(value);
                using (var hash = System.Security.Cryptography.SHA256.Create())
                    report.terrain_signature = BitConverter.ToString(hash.ComputeHash(memory.ToArray())).Replace("-", "").ToLowerInvariant();
            }
            Color baseColor = new Color(.14f, .23f, .18f);
            Texture2D baseTexture = null;
            if (floor != null)
            {
                var renderer = floor.GetComponentInChildren<Renderer>();
                var material = renderer != null ? renderer.sharedMaterial : null;
                if (material != null)
                {
                    baseColor = material.color;
                    baseTexture = material.mainTexture as Texture2D;
                }
            }
            data.terrainLayers = new[] { Layer(folder, "Ground", baseColor, baseTexture),
                Layer(folder, "Road", new Color(.23f, .19f, .14f)) };
            var alpha = new float[128, 128, 2];
            for (int z = 0; z < 128; z++)
            for (int x = 0; x < 128; x++)
            {
                float distance = RoadDistance(new Vector2(x * size / 127 - offset, z * size / 127 - offset), plan);
                float road = 1 - Mathf.SmoothStep(0, 1, Mathf.InverseLerp(plan.cell_size * .55f, plan.cell_size, distance));
                alpha[z, x, 0] = 1 - road; alpha[z, x, 1] = road;
            }
            data.SetAlphamaps(0, 0, alpha);
            AssetDatabase.CreateAsset(data, folder + "/Terrain.asset");
            var terrainObject = Terrain.CreateTerrainGameObject(data);
            SceneManager.MoveGameObjectToScene(terrainObject, scene);
            terrainObject.transform.SetParent(parent, false); terrainObject.transform.position = new Vector3(-offset, 0, -offset);
            terrainObject.name = "Terrain — protected road";
            var terrain = terrainObject.GetComponent<Terrain>();
            terrain.heightmapPixelError = 5; terrain.drawInstanced = true; terrain.Flush();
            var placed = new List<Bounds>();
            var props = new[] { Asset(plan.building_guid, false), Asset(plan.vegetation_guid, false), Asset(plan.prop_guid, false) };
            int index = 0;
            foreach (var cell in plan.scatter)
            {
                var prefab = props[index++ % props.Length] ?? props.FirstOrDefault(p => p != null);
                if (prefab == null) continue;
                var obj = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                obj.transform.SetParent(parent, true);
                obj.transform.rotation = Quaternion.Euler(0, random.Next(4) * 90, 0);
                var bounds = BoundsOf(obj);
                Vector3 target = World(Cell(cell), plan.cell_size);
                float radius = new Vector2(bounds.size.x, bounds.size.z).magnitude * .5f;
                if (RoadDistance(new Vector2(target.x, target.z), plan) < plan.cell_size * 1.25f + radius + .5f ||
                    target.x - radius < -offset || target.z - radius < -offset || target.x + radius > size-offset || target.z + radius > size-offset)
                {
                    UnityEngine.Object.DestroyImmediate(obj); report.skipped_props++; continue;
                }
                float height = terrain.SampleHeight(target) + terrain.transform.position.y;
                obj.transform.position += new Vector3(target.x - bounds.center.x, height - bounds.min.y, target.z - bounds.center.z);
                bounds = BoundsOf(obj);
                if (placed.Any(b => b.Intersects(bounds))) { UnityEngine.Object.DestroyImmediate(obj); report.skipped_props++; continue; }
                placed.Add(bounds); report.decorations++;
            }
            Physics.SyncTransforms();
        }
    }
}
