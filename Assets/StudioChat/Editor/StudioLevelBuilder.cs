using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LocalStudio.Chat
{
    [Serializable] public class StudioLevelCell { public int x, z; }
    [Serializable] public class StudioLevelPlan
    {
        public int version, seed, terrain_width;
        public string id, title, kind, floor_guid, wall_guid, prop_guid, building_guid, vegetation_guid;
        public float cell_size, height_scale;
        public bool blockout;
        public StudioLevelCell[] tiles;
        public StudioLevelCell[] roads, scatter;
        public StudioLevelCell start, goal;
    }
    [Serializable] public class StudioLevelAsset
    {
        public string guid, path, name, role;
        public float[] size;
        public bool collider;
    }
    [Serializable] public class StudioLevelCatalog
    {
        public int version = 1;
        public bool truncated;
        public StudioLevelAsset[] assets;
    }
    [Serializable] public class StudioLevelReport
    {
        public bool success, route_passed, collisions_passed, exit_passed;
        public string scene, plan_id, message, preview, terrain_signature;
        public int floor_cells, walls, route_cells, added_colliders, seed, decorations, skipped_props;
        public Vector3[] route;
    }

    /// <summary>Small deterministic builder. It never executes LLM code or edits an existing scene.</summary>
    public static partial class StudioLevelBuilder
    {
        const string Output = "Assets/Scenes/Generated/StudioLevels";
        static readonly Vector2Int[] Directions = { Vector2Int.right, Vector2Int.left, Vector2Int.up, Vector2Int.down };

        [MenuItem("Tools/Studio/Уровни/Каталог ассетов")]
        public static void ShowCatalog()
        {
            var catalog = Catalog();
            Debug.Log("Studio Levels: найдено ассетов " + JsonUtility.FromJson<StudioLevelCatalog>(catalog).assets.Length);
            EditorUtility.DisplayDialog("Уровни Студии", "Каталог готов. Открой в Студии раздел «Уровни» или попроси Ди собрать уровень из ассетов проекта.", "OK");
        }

        static Bounds BoundsOf(GameObject asset)
        {
            var renderers = asset.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0) return new Bounds(Vector3.zero, Vector3.zero);
            var bounds = renderers[0].bounds;
            foreach (var renderer in renderers.Skip(1)) bounds.Encapsulate(renderer.bounds);
            return bounds;
        }

        public static string Catalog()
        {
            var list = new List<StudioLevelAsset>();
            var ids = AssetDatabase.FindAssets("t:GameObject", new[] { "Assets" });
            foreach (string guid in ids.Take(2001))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Contains("/Generated/StudioLevels/")) continue;
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null || !EditorUtility.IsPersistent(prefab)) continue;
                var bounds = BoundsOf(prefab);
                if (bounds.size.sqrMagnitude < .000001f) continue;
                // "grounded" is a landing pose, not a ground tile. Treat these
                // as conservative suggestions; explicit kit assignment remains available.
                string words = Regex.Replace(prefab.name, "([a-z])([A-Z])", "$1 $2").ToLowerInvariant();
                var tokens = Regex.Matches(words, @"\p{L}+").Cast<Match>().Select(m => m.Value).ToHashSet();
                bool actor = prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length > 0
                    || prefab.GetComponentInChildren<Animator>(true) != null;
                string role = actor ? "prop" :
                    new[] { "floor", "ground", "пол", "земля" }.Any(tokens.Contains) ? "floor" :
                    new[] { "wall", "walls", "стена", "стены" }.Any(tokens.Contains) ? "wall" :
                    new[] { "house", "building", "дом", "здание" }.Any(tokens.Contains) ? "building" :
                    new[] { "tree", "bush", "grass", "дерево", "куст", "трава" }.Any(tokens.Contains) ? "vegetation" : "prop";
                list.Add(new StudioLevelAsset { guid = guid, path = path, name = prefab.name, role = role,
                    size = new[] { bounds.size.x, bounds.size.y, bounds.size.z },
                    collider = prefab.GetComponentsInChildren<Collider>(true).Any(c => !c.isTrigger) });
            }
            return JsonUtility.ToJson(new StudioLevelCatalog { assets = list.ToArray(), truncated = ids.Length > 2000 });
        }

        static GameObject Asset(string guid, bool required)
        {
            if (string.IsNullOrEmpty(guid))
            {
                if (required) throw new InvalidOperationException("Назначь префабы пола и стены или выбери блокинг.");
                return null;
            }
            if (guid.Length != 32 || guid.Any(c => !Uri.IsHexDigit(c))) throw new InvalidOperationException("Неверный GUID ассета.");
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Split('/').Contains(".."))
                throw new InvalidOperationException("Ассет должен находиться в Assets подключённого проекта.");
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null || BoundsOf(prefab).size.sqrMagnitude < .000001f)
                throw new InvalidOperationException("Ассет недоступен или не имеет видимой геометрии: " + path);
            return prefab;
        }

        static Material MaterialFor(string folder, string name, Color color)
        {
            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            var material = new Material(shader) { color = color };
            AssetDatabase.CreateAsset(material, folder + "/" + name + ".mat");
            return material;
        }

        static GameObject Place(GameObject prefab, string name, Vector3 center, Vector3 size,
            Quaternion rotation, Transform parent, Material material, ref int addedColliders)
        {
            var obj = prefab != null ? (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent.gameObject.scene) : GameObject.CreatePrimitive(PrimitiveType.Cube);
            SceneManager.MoveGameObjectToScene(obj, parent.gameObject.scene);
            obj.transform.SetParent(parent, false);
            obj.name = name;
            obj.transform.rotation = Quaternion.identity;
            if (prefab != null)
            {
                var bounds = BoundsOf(obj);
                if (bounds.size.x < .001 || bounds.size.y < .001 || bounds.size.z < .001)
                    throw new InvalidOperationException("Для 3D-профиля нужен объёмный префаб: " + name);
                obj.transform.localScale = Vector3.Scale(obj.transform.localScale,
                    new Vector3(size.x / bounds.size.x, size.y / bounds.size.y, size.z / bounds.size.z));
                bounds = BoundsOf(obj);
                obj.transform.position -= bounds.center;
                var pivot = new GameObject(name + " pivot");
                SceneManager.MoveGameObjectToScene(pivot, parent.gameObject.scene);
                pivot.transform.SetParent(parent, false);
                obj.transform.SetParent(pivot.transform, true);
                pivot.transform.SetPositionAndRotation(center, rotation);
                if (!obj.GetComponentsInChildren<Collider>(true).Any(c => c.enabled && !c.isTrigger))
                {
                    var box = pivot.AddComponent<BoxCollider>(); box.size = size; addedColliders++;
                }
                return pivot;
            }
            obj.transform.SetPositionAndRotation(center, rotation);
            obj.transform.localScale = size;
            obj.GetComponent<Renderer>().sharedMaterial = material;
            return obj;
        }

        static Vector2Int Cell(StudioLevelCell value) => new Vector2Int(value.x, value.z);
        static Vector3 World(Vector2Int cell, float size) => new Vector3(cell.x * size, 0, cell.y * size);

        static void Validate(StudioLevelPlan plan)
        {
            if (plan == null || plan.version != 1 || (plan.kind != "rooms" && plan.kind != "outdoor") || plan.id == null ||
                plan.id.Length != 12 || plan.id.Any(c => !Uri.IsHexDigit(c)) ||
                plan.cell_size < 1 || plan.cell_size > 10 || float.IsNaN(plan.cell_size) ||
                plan.tiles == null || plan.tiles.Length == 0 || plan.tiles.Length > 768 || plan.start == null || plan.goal == null)
                throw new InvalidOperationException("Некорректный или слишком большой план уровня.");
            if (plan.tiles.Any(c => c == null || Math.Abs(c.x) > 256 || Math.Abs(c.z) > 256))
                throw new InvalidOperationException("Координаты уровня вышли за допустимую область.");
            if (plan.kind == "outdoor" && (plan.terrain_width < 9 || plan.terrain_width > 25 ||
                plan.roads == null || plan.roads.Length < 1 || plan.scatter == null || plan.scatter.Length > 120 ||
                plan.height_scale < 0 || plan.height_scale > 12 || float.IsNaN(plan.height_scale)))
                throw new InvalidOperationException("Некорректный рельеф или дорога.");
        }

        static Vector3[] VerifyRoute(Scene scene, HashSet<Vector2Int> tiles, Vector2Int start, Vector2Int goal, float size)
        {
            Physics.SyncTransforms();
            var queue = new Queue<Vector2Int>();
            var parents = new Dictionary<Vector2Int, Vector2Int>();
            queue.Enqueue(start); parents[start] = start;
            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                if (cell == goal) break;
                foreach (var direction in Directions)
                {
                    var next = cell + direction;
                    if (!tiles.Contains(next) || parents.ContainsKey(next)) continue;
                    Vector3 from = World(cell, size), to = World(next, size), delta = to - from;
                    bool supported = Physics.RaycastAll(to + Vector3.up * 3, Vector3.down, 4, ~0, QueryTriggerInteraction.Ignore)
                        .Any(h => h.collider.gameObject.scene == scene && h.normal.y > .6f && Math.Abs(h.point.y) < .15f);
                    bool blocked = Physics.CapsuleCastAll(from + Vector3.up * .4f, from + Vector3.up * 1.4f,
                        .25f, delta.normalized, delta.magnitude, ~0, QueryTriggerInteraction.Ignore)
                        .Any(h => h.collider.gameObject.scene == scene);
                    if (supported && !blocked) { parents[next] = cell; queue.Enqueue(next); }
                }
            }
            if (!parents.ContainsKey(goal)) return new Vector3[0];
            var route = new List<Vector3>(); var point = goal;
            while (point != start) { route.Add(World(point, size)); point = parents[point]; }
            route.Add(World(start, size)); route.Reverse(); return route.ToArray();
        }

        public static string Build(string json)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("Дождись окончания компиляции и останови Play Mode.");
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (string.IsNullOrEmpty(SceneManager.GetSceneAt(i).path))
                    throw new InvalidOperationException("Сначала сохрани открытые безымянные сцены Unity. Студия не будет заменять их без сохранения.");
            var plan = JsonUtility.FromJson<StudioLevelPlan>(json); Validate(plan);
            var floor = Asset(plan.floor_guid, !plan.blockout);
            var wall = Asset(plan.wall_guid, !plan.blockout && plan.kind == "rooms");
            string folder = Output + "/" + plan.id;
            if (Directory.Exists(folder)) throw new InvalidOperationException("Этот план уже собирался. Подготовь новый вариант, чтобы сохранить старый.");
            var previous = SceneManager.GetActiveScene();
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            EditorSceneManager.SetActiveScene(scene);
            try
            {
                Directory.CreateDirectory(folder); AssetDatabase.Refresh();
                File.WriteAllText(folder + "/plan.json", json, System.Text.Encoding.UTF8);
                var floorMat = MaterialFor(folder, "Floor", new Color(.12f, .22f, .24f));
                var wallMat = MaterialFor(folder, "Wall", new Color(.07f, .13f, .15f));
                var root = new GameObject("Studio Level — " + plan.title);
                var cells = new HashSet<Vector2Int>(plan.tiles.Select(Cell));
                var report = new StudioLevelReport { seed = plan.seed, plan_id = plan.id, floor_cells = cells.Count };
                if (plan.kind == "outdoor") BuildTerrain(plan, scene, root.transform, floor, folder, report);
                foreach (var cell in plan.kind == "rooms" ? cells : new HashSet<Vector2Int>())
                {
                    Vector3 center = World(cell, plan.cell_size);
                    Place(floor, "Floor " + cell, center + Vector3.down * .15f, new Vector3(plan.cell_size, .3f, plan.cell_size),
                        Quaternion.identity, root.transform, floorMat, ref report.added_colliders);
                    foreach (var direction in Directions)
                    {
                        if (cells.Contains(cell + direction)) continue;
                        var offset = new Vector3(direction.x, 0, direction.y) * plan.cell_size * .5f;
                        Place(wall, "Wall " + cell + " " + direction, center + offset + Vector3.up * 1.4f,
                            new Vector3(plan.cell_size + .2f, 2.8f, .2f), direction.x != 0 ? Quaternion.Euler(0, 90, 0) : Quaternion.identity,
                            root.transform, wallMat, ref report.added_colliders);
                        report.walls++;
                    }
                }
                var prop = Asset(plan.prop_guid, false);
                if (prop != null && plan.kind == "rooms")
                {
                    var random = new System.Random(plan.seed);
                    var candidates = cells.Where(c => c != Cell(plan.start) && c != Cell(plan.goal) &&
                        Directions.All(d => cells.Contains(c + d))).OrderBy(_ => random.Next()).Take(Math.Min(12, cells.Count / 20));
                    foreach (var cell in candidates)
                    {
                        var decoration = (GameObject)PrefabUtility.InstantiatePrefab(prop, scene);
                        decoration.transform.SetParent(root.transform, true);
                        var bounds = BoundsOf(decoration);
                        if (Mathf.Max(bounds.size.x, bounds.size.z) > plan.cell_size * .4f) { UnityEngine.Object.DestroyImmediate(decoration); continue; }
                        decoration.transform.position += World(cell, plan.cell_size) + new Vector3(plan.cell_size * .3f, -bounds.min.y, plan.cell_size * .3f);
                    }
                }
                report.route = VerifyRoute(scene, cells, Cell(plan.start), Cell(plan.goal), plan.cell_size);
                report.route_cells = report.route.Length;
                report.route_passed = report.route.Length > 0;
                report.collisions_passed = report.route_passed;
                var start = new GameObject("START"); start.transform.position = World(Cell(plan.start), plan.cell_size) + Vector3.up;
                var exit = GameObject.CreatePrimitive(PrimitiveType.Cube); exit.name = "EXIT";
                exit.transform.position = World(Cell(plan.goal), plan.cell_size) + Vector3.up;
                exit.transform.localScale = new Vector3(.6f, 1.8f, .6f);
                exit.GetComponent<Collider>().isTrigger = true;
                var exitMat = MaterialFor(folder, "Exit", new Color(.8f, .75f, .2f));
                exit.GetComponent<Renderer>().sharedMaterial = exitMat;
                Physics.SyncTransforms();
                var goalPosition = World(Cell(plan.goal), plan.cell_size);
                report.exit_passed = cells.Contains(Cell(plan.goal)) && Physics.OverlapCapsule(goalPosition + Vector3.up * .4f,
                    goalPosition + Vector3.up * 1.4f, .25f, ~0, QueryTriggerInteraction.Collide).Contains(exit.GetComponent<Collider>());
                var cameraObject = new GameObject("Overview");
                var camera = cameraObject.AddComponent<Camera>(); camera.backgroundColor = new Color(.03f, .06f, .07f);
                camera.scene = scene; camera.depth = 10; camera.allowHDR = false;
                camera.clearFlags = CameraClearFlags.SolidColor; camera.orthographic = true;
                var all = new Bounds(World(cells.First(), plan.cell_size), Vector3.zero);
                foreach (var cell in cells) all.Encapsulate(World(cell, plan.cell_size));
                camera.orthographicSize = Mathf.Max(8, Mathf.Max(all.size.z, all.size.x / (16f / 9)) * .6f + plan.cell_size);
                cameraObject.transform.position = all.center + new Vector3(0, Mathf.Max(30, all.size.x), -8);
                cameraObject.transform.LookAt(all.center);
                var light = new GameObject("Sun").AddComponent<Light>(); light.type = LightType.Directional;
                light.transform.rotation = Quaternion.Euler(50, -30, 0); light.intensity = .8f;
                RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(.25f, .3f, .32f);
                RenderSettings.skybox = null; RenderSettings.reflectionIntensity = .15f; RenderSettings.fog = false;
                report.success = report.route_passed && report.collisions_passed && report.exit_passed;
                report.scene = folder + "/Level.unity";
                report.preview = folder + "/preview.png";
                report.message = report.success ? "Маршрут, физические коллизии и выход проверены." : "Проверка маршрута не пройдена: вариант оставлен для исправления.";
                Preview(camera, report.preview, report.route);
                File.WriteAllText(folder + "/verification.json", JsonUtility.ToJson(report, true), System.Text.Encoding.UTF8);
                if (!EditorSceneManager.SaveScene(scene, report.scene))
                    throw new InvalidOperationException("Unity не сохранила новую сцену уровня.");
                // Keep user scenes and dirty variants. Repeated generation must not accumulate old test worlds/lights.
                for (int i = SceneManager.sceneCount - 1; i >= 0; i--)
                {
                    var old = SceneManager.GetSceneAt(i);
                    if (old != scene && !old.isDirty && old.path.StartsWith(Output + "/", StringComparison.Ordinal))
                        EditorSceneManager.CloseScene(old, true);
                }
                AssetDatabase.Refresh();
                Selection.activeGameObject = root;
                SceneView.lastActiveSceneView?.Frame(new Bounds(all.center, all.size + Vector3.one * 8), false);
                return JsonUtility.ToJson(report);
            }
            catch
            {
                EditorSceneManager.CloseScene(scene, true);
                if (previous.IsValid()) EditorSceneManager.SetActiveScene(previous);
                throw;
            }
        }

        sealed class TerrainSnapshot
        {
            public Terrain terrain; public bool enabled; public GameObject obj;public Mesh mesh;public Material material;
        }

        static void TerrainSnapshots(GameObject[] roots, Scene previewScene, Shader shader, List<TerrainSnapshot> snapshots)
        {
            // Terrain's native draw path does not appear in the isolated preview
            // scene. Use its actual heightmap for this technical thumbnail
            // only; the saved scene keeps its original Terrain and TerrainCollider.
            foreach(var terrain in roots.SelectMany(root=>root.GetComponentsInChildren<Terrain>()).Where(t=>t.enabled))
            {
                var item=new TerrainSnapshot { terrain=terrain, enabled=terrain.enabled };snapshots.Add(item);
                var data=terrain.terrainData;int n=data.heightmapResolution;
                var heights=data.GetHeights(0,0,n,n);
                var vertices=new Vector3[n*n];
                var indices=new int[(n-1)*(n-1)*6];int at=0;
                for(int z=0;z<n;z++)for(int x=0;x<n;x++) {
                    int i=z*n+x;float u=(float)x/(n-1),v=(float)z/(n-1);
                    vertices[i]=new Vector3(u*data.size.x,heights[z,x]*data.size.y,v*data.size.z);
                    if(x<n-1 && z<n-1) {
                        indices[at++]=i;indices[at++]=i+n;indices[at++]=i+1;
                        indices[at++]=i+1;indices[at++]=i+n;indices[at++]=i+n+1;
                    }
                }
                item.mesh=new Mesh { indexFormat=n*n>65535 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16 };
                item.mesh.vertices=vertices;item.mesh.triangles=indices;item.mesh.RecalculateNormals();
                item.material=new Material(shader) { color=new Color(.18f,.28f,.21f) };
                item.obj=new GameObject("Temporary terrain thumbnail");SceneManager.MoveGameObjectToScene(item.obj,previewScene);
                item.obj.transform.position=terrain.transform.position;
                item.obj.AddComponent<MeshFilter>().sharedMesh=item.mesh;item.obj.AddComponent<MeshRenderer>().sharedMaterial=item.material;
                terrain.enabled=false;
            }
        }

        static void Preview(Camera camera, string path, Vector3[] route)
        {
            var previous = RenderTexture.active;
            var graphicsPipeline = UnityEngine.Rendering.GraphicsSettings.renderPipelineAsset;
            var qualityPipeline = QualitySettings.renderPipeline;
            var sourceScene = camera.gameObject.scene;
            var roots = sourceScene.GetRootGameObjects();
            var previewScene = EditorSceneManager.NewPreviewScene();
            var target = RenderTexture.GetTemporary(1280, 720, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var image = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            var terrainSnapshots = new List<TerrainSnapshot>();
            var routeObjects = new List<GameObject>();Material routeMaterial=null;
            try
            {
                foreach (var root in roots) SceneManager.MoveGameObjectToScene(root, previewScene);
                camera.scene = previewScene;
                camera.overrideSceneCullingMask = EditorSceneManager.GetSceneCullingMask(previewScene);
                camera.targetTexture = target;
                // RenderWithShader is a built-in replacement pass. A 2D URP
                // editor otherwise returns a dark/empty 3D terrain overview.
                UnityEngine.Rendering.GraphicsSettings.renderPipelineAsset = null;
                QualitySettings.renderPipeline = null;
                var shader = Shader.Find("Hidden/Studio/LevelPreview");
                if (shader == null) throw new InvalidOperationException("Не найден шейдер технического превью уровня.");
                TerrainSnapshots(roots,previewScene,shader,terrainSnapshots);
                // Show the route actually accepted by the capsule/ground checks.
                // These markers are thumbnail-only, never stored in the level.
                routeMaterial=new Material(shader) { color=new Color(.15f,.85f,.8f) };
                for(int i=1;route!=null && i<route.Length;i++) {
                    var from=route[i-1]+Vector3.up*.16f;var to=route[i]+Vector3.up*.16f;
                    var marker=GameObject.CreatePrimitive(PrimitiveType.Cube);routeObjects.Add(marker);
                    SceneManager.MoveGameObjectToScene(marker,previewScene);
                    marker.transform.position=(from+to)*.5f;marker.transform.rotation=Quaternion.LookRotation(to-from);
                    marker.transform.localScale=new Vector3(.22f,.08f,Vector3.Distance(from,to)+.1f);
                    marker.GetComponent<Renderer>().sharedMaterial=routeMaterial;
                }
                camera.RenderWithShader(shader, "");
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0); image.Apply();
                File.WriteAllBytes(path, image.EncodeToPNG());
            }
            finally
            {
                camera.targetTexture = null; RenderTexture.active = previous;
                foreach(var marker in routeObjects)if(marker!=null)UnityEngine.Object.DestroyImmediate(marker);
                if(routeMaterial!=null)UnityEngine.Object.DestroyImmediate(routeMaterial);
                foreach(var item in terrainSnapshots) {
                    if(item.terrain!=null)item.terrain.enabled=item.enabled;
                    if(item.obj!=null)UnityEngine.Object.DestroyImmediate(item.obj);
                    if(item.mesh!=null)UnityEngine.Object.DestroyImmediate(item.mesh);
                    if(item.material!=null)UnityEngine.Object.DestroyImmediate(item.material);
                }
                foreach (var root in roots) if (root != null) SceneManager.MoveGameObjectToScene(root, sourceScene);
                camera.scene = sourceScene; camera.overrideSceneCullingMask = 0;
                UnityEngine.Rendering.GraphicsSettings.renderPipelineAsset = graphicsPipeline;
                QualitySettings.renderPipeline = qualityPipeline;
                EditorSceneManager.ClosePreviewScene(previewScene);
                RenderTexture.ReleaseTemporary(target); UnityEngine.Object.DestroyImmediate(image);
            }
        }
    }
}
