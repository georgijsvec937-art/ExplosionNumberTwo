using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace LocalStudio.Chat
{
    internal static class StudioRendererInspector
    {
        [Serializable] class Report { public string scene, details, readout; }

        static string PathOf(Transform t) => t.parent ? PathOf(t.parent) + "/" + t.name : t.name;
        static string F(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        static string Describe(SpriteRenderer sr)
        {
            var p = sr.transform.position;
            return PathOf(sr.transform) + " | ID " + GlobalObjectId.GetGlobalObjectIdSlow(sr) +
                " | X=" + F(p.x) + ", Y=" + F(p.y) + " | SpriteRenderer.enabled=" +
                (sr.enabled ? "true" : "false") + ", activeInHierarchy=" + sr.gameObject.activeInHierarchy +
                ", sortingLayer=" + sr.sortingLayerName + " (value=" + SortingLayer.GetLayerValueFromID(sr.sortingLayerID) +
                "), sortingOrder=" + sr.sortingOrder;
        }

        static string MaterialEvidence(SpriteRenderer sr)
        {
            var result = new StringBuilder();
            foreach (var behaviour in sr.GetComponents<MonoBehaviour>())
            {
                if (!behaviour) continue;
                using (var serialized = new SerializedObject(behaviour))
                {
                    var names = serialized.FindProperty("names");
                    var values = serialized.FindProperty("values");
                    if (names == null || values == null || !names.isArray || !values.isArray) continue;
                    var pairs = new List<string>();
                    for (int i = 0; i < Math.Min(12, Math.Min(names.arraySize, values.arraySize)); i++)
                    {
                        var key = names.GetArrayElementAtIndex(i);
                        var val = values.GetArrayElementAtIndex(i);
                        if (key.propertyType == SerializedPropertyType.String && val.propertyType == SerializedPropertyType.Float)
                            pairs.Add(key.stringValue + "=" + F(val.floatValue));
                    }
                    if (pairs.Count == 0) continue;
                    var script = MonoScript.FromMonoBehaviour(behaviour);
                    result.AppendLine(behaviour.GetType().Name + " Inspector: " + string.Join(", ", pairs));
                    if (!script) continue;
                    var lines = script.text.Split('\n');
                    int index = Array.FindIndex(lines, line => Regex.IsMatch(line, @"^\s*(?:(?:private|protected|public)\s+)?void\s+OnEnable\s*\("));
                    if (index >= 0)
                    {
                        result.AppendLine(AssetDatabase.GetAssetPath(script) + ":" + (index + 1));
                        for (int i = index; i < Math.Min(lines.Length,index+14); i++)
                        {
                            result.AppendLine(lines[i].Trim());
                            if (lines[i].Trim() == "}") break;
                        }
                    }
                }
            }
            return result.ToString();
        }

        public static string Inspect(string request)
        {
            var scene = SceneManager.GetActiveScene();
            var text = new StringBuilder();
            var readout = new StringBuilder();
            var all = scene.GetRootGameObjects().SelectMany(go => go.GetComponentsInChildren<SpriteRenderer>(true)).ToArray();
            var words = new HashSet<string>(Regex.Matches(request ?? "", @"[\w-]+").Cast<Match>().Select(m => m.Value), StringComparer.OrdinalIgnoreCase);
            if (Regex.IsMatch(request ?? "", @"\bвод(?:а|у|ы|ой|е)\b", RegexOptions.IgnoreCase)) words.Add("Water");
            var id = words.FirstOrDefault(w => w.StartsWith("GlobalObjectId_V1-", StringComparison.Ordinal));
            var selected = Selection.activeGameObject ? Selection.activeGameObject.GetComponent<SpriteRenderer>() : null;
            var found = new List<SpriteRenderer>();
            if (id != null && GlobalObjectId.TryParse(id, out var gid))
            {
                var sr = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid) as SpriteRenderer;
                if (sr && sr.gameObject.scene == scene) found.Add(sr);
            }
            else
            {
                found.AddRange(all.Where(r => words.Contains(r.name)));
                bool useSelection = Regex.IsMatch(request ?? "", @"выбран|выделен|selected", RegexOptions.IgnoreCase);
                if (useSelection && selected && selected.gameObject.scene == scene && (found.Count == 0 || found.Contains(selected)))
                {
                    found.Clear();
                    found.Add(selected);
                }
            }
            var x = Regex.Match(request ?? "", @"\b[xх]\s*(?:[=≈:]|около)?\s*(-?\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (x.Success && float.TryParse(x.Groups[1].Value.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out float coord))
                found = found.Where(r => Mathf.Abs(r.transform.position.x - coord) <= 0.51f).ToList();
            if (found.Count == 0) text.AppendLine("Цель не определена. Нужен объект Hierarchy, имя или ID SpriteRenderer.");
            else if (found.Count > 1)
            {
                text.AppendLine("Несколько совпадений (" + found.Count + "). Уточни координату или ID.");
                foreach (var sr in found.Take(6)) text.AppendLine(Describe(sr));
            }
            else
            {
                var sr = found[0];
                var material = MaterialEvidence(sr);
                string target = Describe(sr);
                text.AppendLine("Целевой компонент: " + target);
                text.Append(material);
                readout.AppendLine("**" + scene.name + " · " + PathOf(sr.transform) + "**");
                readout.AppendLine("Сейчас в Inspector `SpriteRenderer.enabled = " + (sr.enabled ? "true" : "false") +
                    "`. X=" + F(sr.transform.position.x) + ", Y=" + F(sr.transform.position.y) +
                    ". Слой `" + sr.sortingLayerName + "`, порядок " + sr.sortingOrder + ".");
                readout.AppendLine("ID компонента: `" + GlobalObjectId.GetGlobalObjectIdSlow(sr) + "`.");
                if (!sr.gameObject.activeInHierarchy) readout.AppendLine("Сам GameObject неактивен в иерархии.");
                // Intersections are candidates for a controlled visibility comparison, not proof of occlusion.
                var peers = all.Where(r => r!=sr && r.enabled && r.gameObject.activeInHierarchy &&
                    new Rect(r.bounds.min,r.bounds.size).Overlaps(new Rect(sr.bounds.min,sr.bounds.size)) &&
                    (Regex.IsMatch(r.name, "wall|стен", RegexOptions.IgnoreCase) || words.Contains(r.name)))
                    .OrderBy(r => (r.bounds.center-sr.bounds.center).sqrMagnitude).Take(2);
                foreach (var peer in peers)
                {
                    text.AppendLine("Пересекается по XY: " + Describe(peer));
                    int layer = SortingLayer.GetLayerValueFromID(sr.sortingLayerID);
                    int other = SortingLayer.GetLayerValueFromID(peer.sortingLayerID);
                    string relative = layer > other ? "выше" : layer < other ? "ниже" : "совпадает";
                    readout.AppendLine("• " + PathOf(peer.transform) + ": слой `" + peer.sortingLayerName +
                        "`, порядок " + peer.sortingOrder + ". Приоритет слоя цели " + relative +
                        " (" + layer + " и " + other + ").");
                }
                if (material.Length > 0) readout.AppendLine("\nДанные компонента и его обработчик из проекта:\n```text\n" +
                    material.TrimEnd() + "\n```");
                readout.AppendLine(sr.enabled
                    ? "Чтобы проверить перекрытие, зафиксируй ракурс, временно выключи этот SpriteRenderer, сравни кадр и верни значение через Undo."
                    : "Этот SpriteRenderer сейчас выключен. Сравни кадр с исходным, затем верни значение через Undo и повтори кадр с той же камеры.");
            }
            return JsonUtility.ToJson(new Report{scene=scene.path, details=text.ToString(), readout=readout.Length > 0 ? readout.ToString() : text.ToString()});
        }
    }
}
