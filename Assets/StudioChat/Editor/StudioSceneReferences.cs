using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace LocalStudio.Chat
{
    internal static class StudioSceneReferences
    {
        [Serializable] class Report { public string scene, details; }
        class Entry
        {
            public MonoBehaviour owner;
            public Object target;
        }

        static string PathOf(Transform t) => AnimationUtility.CalculateTransformPath(t, null);
        static Transform TransformOf(Object target)
        {
            if (target is Component component) return component.transform;
            return target is GameObject go ? go.transform : null;
        }

        static Type ScriptReferenceType(Type ownerType, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var type = ownerType; type != typeof(MonoBehaviour) && type != null; type = type.BaseType)
            {
                var field = type.GetField(name, flags);
                if (field != null) return field.FieldType.IsSubclassOf(typeof(MonoBehaviour)) ? field.FieldType : null;
            }
            return null;
        }

        // A different script on a sibling can corroborate a possible connection.
        // Only use a typed field with one locally referenced target.
        static string LocalEvidence(Entry empty, IEnumerable<Entry> references, string field)
        {
            Entry witness = null;
            Object uniqueTarget = null;
            foreach (var reference in references)
            {
                if (uniqueTarget && uniqueTarget != reference.target) return "";
                uniqueTarget = reference.target;
                if (reference.owner.GetType() != empty.owner.GetType()) witness = reference;
            }
            if (witness == null) return "";
            return "; у " + PathOf(witness.owner.transform) + " · " + witness.owner.GetType().Name + "." + field
                + " = " + PathOf(TransformOf(witness.target)) + " (" + witness.target.GetType().Name
                + "). Это возможная цель по связи соседнего компонента; проверь в Play Mode";
        }

        // Only suggest a corresponding direct sibling when the name and component
        // type identify exactly one object in the affected instance.
        static string CorrespondingSibling(Entry empty, Entry peer, Transform target)
        {
            var parent = empty.owner.transform.parent;
            if (!parent || target.parent != peer.owner.transform.parent) return "";
            var matches = new List<Transform>();
            foreach (Transform child in parent)
                if (child.name == target.name && (peer.target is GameObject ||
                    child.GetComponents(peer.target.GetType()).Length == 1)) matches.Add(child);
            return matches.Count == 1 ? "; кандидат по аналогии: " + PathOf(matches[0]) : "";
        }

        public static string Inspect()
        {
            var scene = SceneManager.GetActiveScene();
            var groups = new Dictionary<(Type, string, string), List<Entry>>();
            int inspected = 0;
            bool partial = false;
            foreach (var root in scene.GetRootGameObjects())
            {
                foreach (var owner in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (!owner || owner.GetType().Assembly.GetName().Name.StartsWith("Unity.", StringComparison.Ordinal))
                        continue;
                    if (++inspected > 1500) { partial = true; break; }
                    using (var serialized = new SerializedObject(owner))
                    {
                        var field = serialized.GetIterator();
                        if (!field.NextVisible(true)) continue;
                        do
                        {
                            if (field.propertyType != SerializedPropertyType.ObjectReference || field.name == "m_Script") continue;
                            var target = field.objectReferenceValue;
                            if (target && (!TransformOf(target) || EditorUtility.IsPersistent(target))) continue;
                            var key = (owner.GetType(), owner.name, field.propertyPath);
                            if (!groups.TryGetValue(key, out var entries)) groups[key] = entries = new List<Entry>();
                            entries.Add(new Entry { owner = owner, target = target });
                        } while (field.NextVisible(false));
                    }
                }
                if (partial) break;
            }
            var result = new StringBuilder();
            var types = groups.Keys.Select(key => (key.Item1, key.Item3)).Distinct()
                .ToDictionary(key => key, key => ScriptReferenceType(key.Item1, key.Item2));
            var local = (from pair in groups
                         let type = types[(pair.Key.Item1, pair.Key.Item3)]
                         where type != null
                         from entry in pair.Value
                         let parent = entry.owner.transform.parent
                         where parent && entry.target && TransformOf(entry.target).IsChildOf(parent)
                         select (key: (parent, pair.Key.Item3, type), entry))
                        .ToLookup(item => item.key, item => item.entry);
            foreach (var group in groups)
            {
                var peer = group.Value.FirstOrDefault(entry => entry.target);
                foreach (var empty in group.Value.Where(entry => !entry.target))
                {
                    string field = group.Key.Item3;
                    string evidence;
                    if (peer != null)
                    {
                        var target = TransformOf(peer.target);
                        evidence = "; у " + PathOf(peer.owner.transform) + " = " + PathOf(target)
                            + CorrespondingSibling(empty, peer, target);
                    }
                    else
                    {
                        var type = types[(group.Key.Item1, field)];
                        evidence = LocalEvidence(empty, local[(empty.owner.transform.parent, field, type)], field);
                        if (evidence.Length == 0) continue;
                    }
                    string script = AssetDatabase.GetAssetPath(MonoScript.FromMonoBehaviour(empty.owner));
                    string line = PathOf(empty.owner.transform) + " · " + group.Key.Item1.Name + "." + field
                        + " = None" + evidence + "; скрипт: " + script;
                    if (result.Length + line.Length > 4400) { partial = true; break; }
                    result.AppendLine(line);
                }
                if (result.Length >= 4400) break;
            }
            if (result.Length == 0) result.Append("Сравнение экземпляров и ссылок соседних компонентов не выявило возможной недостающей привязки.");
            if (partial) result.Append(" Проверка ограничена по объёму.");
            return JsonUtility.ToJson(new Report { scene = scene.path, details = result.ToString() });
        }
    }
}
