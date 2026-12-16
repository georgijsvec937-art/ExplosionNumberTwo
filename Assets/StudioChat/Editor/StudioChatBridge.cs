using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Net;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEditor.Build.Reporting;
using System.IO;

namespace LocalStudio.Chat
{
    [Serializable] internal class StudioComponentInfo { public string type; public string script; }
    [Serializable] internal class StudioSelectionInfo
    {
        public string name, hierarchy_path, asset_path, tag, local_position, position, rotation, scale;
        public int layer;
        public bool active;
        public StudioComponentInfo[] components;
    }
    [Serializable] internal class StudioUnitySnapshot
    {
        public string session_id, project_name, project_path, unity_version, scene_name, scene_path;
        public bool scene_dirty, building_player, can_inspect_references, can_inspect_renderers, can_read_selected_number;
        public StudioSelectionInfo selection;
        public string[] console;
        public string[] build_scenes;
        public string build_target;
    }
    [Serializable] internal class StudioUnityCommand
    {
        public string id, action, build_output, gallery_request, level_request, renderer_query, number_field;
        public string[] build_scenes;
        public bool development;
        public double created;
    }
    [Serializable] internal class StudioUnityCommandEnvelope { public StudioUnityCommand command; }
    [Serializable] internal class StudioPendingCommand
    {
        public string id, action, message;
        public long started_ticks;
        public bool ready, success, cancelled;
        public string[] console;
        public string build_result, build_output;
    }
    [Serializable] internal class StudioUnityCommandResult
    {
        public string id, session_id, message;
        public bool success, cancelled;
        public string[] console;
        public string build_result, build_output;
    }
    [Serializable] internal class StudioStringList { public string[] items; }

    [InitializeOnLoad]
    internal static class StudioChatBridge
    {
        const string BaseUrl = "http://127.0.0.1:7860";
        static readonly string ProjectKey = BuildProjectKey();
        static readonly string SessionId = LoadSessionId();
        static readonly List<string> Logs = new List<string>();
        static readonly List<string> CommandLogs = new List<string>();
        static readonly ConcurrentQueue<StudioUnityCommand> ReceivedCommands = new ConcurrentQueue<StudioUnityCommand>();
        static bool reconnectPending;
        static readonly string ConnectRequestPath = Path.Combine(
            Directory.GetParent(Application.dataPath).FullName, "Library", "StudioChat.connect");
        static double nextConnectCheck;
        static double nextHeartbeat;
        static double nextCommandPoll;
        static double nextResultAttempt;
        static bool commandPollInFlight, resultInFlight;
        static StudioPendingCommand pendingCommand;
        internal static bool Connected { get; private set; }
        internal static string LastError { get; private set; } = "";

        static StudioChatBridge()
        {
            Selection.selectionChanged += Changed;
            EditorSceneManager.activeSceneChangedInEditMode += SceneChanged;
            EditorApplication.hierarchyChanged += Changed;
            EditorApplication.update += Update;
            Application.logMessageReceived += LogReceived;
            CompilationPipeline.assemblyCompilationFinished += AssemblyCompilationFinished;
            // Script compilation reloads the editor domain. That is a temporary
            // pause, not a person's request to disconnect the project.
            AssemblyReloadEvents.beforeAssemblyReload += () => SaveReconnect(Connected);
            LoadPendingCommand();
            if (EditorPrefs.GetBool(ProjectPreference("Reconnect"), false))
                reconnectPending = true;
        }

        static string BuildProjectKey()
        {
            unchecked
            {
                int hash = 17;
                foreach (char value in Application.dataPath.ToLowerInvariant()) hash = hash * 31 + value;
                return hash.ToString("X8");
            }
        }

        static string ProjectPreference(string name) => "LocalStudio.Chat." + ProjectKey + "." + name;

        static string LoadSessionId()
        {
            string key = ProjectPreference("SessionId");
            string value = EditorPrefs.GetString(key, "");
            if (!string.IsNullOrEmpty(value)) return value;
            value = Guid.NewGuid().ToString("N");
            EditorPrefs.SetString(key, value);
            return value;
        }

        static void SaveReconnect(bool value)
        {
            EditorPrefs.SetBool(ProjectPreference("Reconnect"), value);
        }

        [MenuItem("Tools/Студия/Связь с чатом")]
        public static void OpenWindow() => StudioChatWindow.Open();

        internal static void Connect()
        {
            Connected = true;
            SaveReconnect(true);
            LastError = "";
            Post("/api/unity/live/connect", JsonUtility.ToJson(BuildSnapshot()), true);
            nextHeartbeat = EditorApplication.timeSinceStartup + 3.0;
            nextCommandPoll = EditorApplication.timeSinceStartup + 1.0;
            Repaint();
        }

        internal static void Disconnect()
        {
            Connected = false;
            SaveReconnect(false);
            Post("/api/unity/live/disconnect", "{}");
            Repaint();
        }

        internal static void SendSnapshot()
        {
            if (!Connected) return;
            // A temporary Studio restart is not an explicit disconnection.
            // Keep retrying heartbeats; a 409 still revokes the connection.
            Post("/api/unity/live/heartbeat", JsonUtility.ToJson(BuildSnapshot()));
            nextHeartbeat = EditorApplication.timeSinceStartup + 3.0;
        }

        static void Update()
        {
            // delayCall waits for inspectors to update. A minimized Editor can
            // keep heartbeating yet never run that callback. Commands and
            // post-domain-reload reconnects must run on the editor update loop.
            bool requested = ConsumeConnectRequest();
            if (reconnectPending || requested) { reconnectPending = false; Connect(); }
            bool galleryRunning = pendingCommand?.action == "gallery_verify" && !pendingCommand.ready;
            if (Connected && (pendingCommand == null || galleryRunning) && ReceivedCommands.TryDequeue(out var command))
            {
                if (pendingCommand == null) BeginCommand(command);
                else if (command.action == "gallery_cancel" && command.id == pendingCommand.id)
                {
                    try { InvokeGallery("CancelStudioVerification", command.id); }
                    catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                }
            }
            if (Connected && EditorApplication.timeSinceStartup >= nextHeartbeat) SendSnapshot();
            if (Connected && (pendingCommand == null || galleryRunning) && !commandPollInFlight &&
                EditorApplication.timeSinceStartup >= nextCommandPoll) PollCommand();
            if (pendingCommand != null) UpdatePendingCommand();
        }

        static bool ConsumeConnectRequest()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextConnectCheck) return false;
            nextConnectCheck = now + 2.0;
            if (!File.Exists(ConnectRequestPath)) return false;
            try
            {
                bool fresh = (DateTime.UtcNow - File.GetLastWriteTimeUtc(ConnectRequestPath)).TotalSeconds < 120;
                File.Delete(ConnectRequestPath);
                return fresh;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        static void Changed() { if (Connected) SendSnapshot(); Repaint(); }
        static void SceneChanged(Scene oldScene, Scene newScene) => Changed();

        static void LogReceived(string condition, string stackTrace, LogType type)
        {
            if (!Connected) return;
            Logs.Add(type + ": " + condition);
            if (Logs.Count > 30) Logs.RemoveAt(0);
        }

        static void AssemblyCompilationFinished(string assemblyPath, CompilerMessage[] messages)
        {
            if (pendingCommand == null || pendingCommand.action != "compile") return;
            foreach (var item in messages)
            {
                string text = item.type + ": " + item.message;
                if (!string.IsNullOrEmpty(item.file)) text += " (" + item.file + ":" + item.line + ")";
                CommandLogs.Add(text);
            }
            SavePendingCommand();
        }

        static StudioUnitySnapshot BuildSnapshot()
        {
            var scene = SceneManager.GetActiveScene();
            return new StudioUnitySnapshot
            {
                session_id = SessionId,
                project_name = System.IO.Path.GetFileName(System.IO.Directory.GetParent(Application.dataPath).FullName),
                project_path = System.IO.Directory.GetParent(Application.dataPath).FullName,
                unity_version = Application.unityVersion,
                build_target = EditorUserBuildSettings.activeBuildTarget.ToString(),
                building_player = BuildPipeline.isBuildingPlayer,
                can_inspect_references = true,
                can_inspect_renderers = true,
                can_read_selected_number = true,
                build_scenes = EnabledBuildScenes(),
                scene_name = scene.IsValid() ? scene.name : "",
                scene_path = scene.IsValid() ? scene.path : "",
                scene_dirty = scene.IsValid() && scene.isDirty,
                selection = BuildSelection(),
                console = Logs.ToArray()
            };
        }

        static StudioSelectionInfo BuildSelection()
        {
            var obj = Selection.activeObject;
            if (obj == null) return null;
            var go = Selection.activeGameObject;
            var info = new StudioSelectionInfo { name = obj.name, asset_path = AssetDatabase.GetAssetPath(obj) };
            if (go == null) return info;
            info.hierarchy_path = HierarchyPath(go.transform);
            info.tag = go.tag;
            info.layer = go.layer;
            info.active = go.activeInHierarchy;
            info.local_position = go.transform.localPosition.ToString("G7", System.Globalization.CultureInfo.InvariantCulture);
            info.position = go.transform.position.ToString("F3");
            info.rotation = go.transform.eulerAngles.ToString("F3");
            info.scale = go.transform.localScale.ToString("F3");
            var components = new List<StudioComponentInfo>();
            foreach (var component in go.GetComponents<Component>())
            {
                if (component == null) { components.Add(new StudioComponentInfo { type = "Missing Script", script = "" }); continue; }
                string script = "";
                var behaviour = component as MonoBehaviour;
                if (behaviour != null)
                {
                    var mono = MonoScript.FromMonoBehaviour(behaviour);
                    if (mono != null) script = AssetDatabase.GetAssetPath(mono);
                }
                components.Add(new StudioComponentInfo { type = component.GetType().FullName, script = script });
            }
            info.components = components.ToArray();
            return info;
        }

        [Serializable] sealed class InspectorNumber
        {
            public string scene, path, component, component_id, field, label;
            public double value;
        }

        static string ReadSelectedNumber(string field)
        {
            var go = Selection.activeGameObject;
            if (!go || !go.scene.IsValid() || go.scene != SceneManager.GetActiveScene())
                throw new InvalidOperationException("Выбери объект в Hierarchy активной сцены.");
            InspectorNumber result = null;
            foreach (var behaviour in go.GetComponents<MonoBehaviour>())
            {
                if (!behaviour) continue;
                using (var serialized = new SerializedObject(behaviour))
                {
                    var item = serialized.GetIterator();
                    bool enterRoot = true;
                    while (item.NextVisible(enterRoot))
                    {
                        enterRoot = false;
                        if (item.propertyPath != field || (item.propertyType != SerializedPropertyType.Float &&
                            item.propertyType != SerializedPropertyType.Integer)) continue;
                        if (result != null) throw new InvalidOperationException("Поле найдено в нескольких компонентах.");
                        result = new InspectorNumber {
                            scene = go.scene.path, path = HierarchyPath(go.transform), component = behaviour.GetType().FullName,
                            component_id = GlobalObjectId.GetGlobalObjectIdSlow(behaviour).ToString(),
                            field = field, label = item.displayName,
                            value = item.propertyType == SerializedPropertyType.Integer ? item.longValue : item.doubleValue
                        };
                    }
                }
            }
            if (result == null) throw new InvalidOperationException("Числовое поле не найдено у выбранного объекта.");
            return JsonUtility.ToJson(result);
        }

        static string HierarchyPath(Transform t)
        {
            string path = t.name;
            while (t.parent != null) { t = t.parent; path = t.name + "/" + path; }
            return path;
        }

        static void PollCommand()
        {
            commandPollInFlight = true;
            nextCommandPoll = EditorApplication.timeSinceStartup + 1.0;
            try
            {
                var client = new WebClient();
                client.DownloadStringCompleted += (sender, args) =>
                {
                    commandPollInFlight = false;
                    if (args.Error == null)
                    {
                        LastError = "";
                        var envelope = JsonUtility.FromJson<StudioUnityCommandEnvelope>(args.Result);
                        if (envelope?.command != null && !string.IsNullOrEmpty(envelope.command.id))
                            ReceivedCommands.Enqueue(envelope.command);
                    }
                    else
                    {
                        var webError = args.Error as WebException;
                        var response = webError != null ? webError.Response as HttpWebResponse : null;
                        if (response != null && response.StatusCode == HttpStatusCode.Conflict)
                        {
                            Connected = false;
                            SaveReconnect(false);
                            LastError = "Связь команд Unity остановлена в Студии.";
                        }
                    }
                    client.Dispose();
                };
                string query = "/api/unity/live/commands/next?session_id=" + Uri.EscapeDataString(SessionId);
                if (pendingCommand?.action == "gallery_verify")
                    query += "&pending_gallery_id=" + Uri.EscapeDataString(pendingCommand.id);
                client.DownloadStringAsync(new Uri(BaseUrl + query));
            }
            catch (Exception e)
            {
                commandPollInFlight = false;
                LastError = e.Message;
            }
        }

        static void BeginCommand(StudioUnityCommand command)
        {
            if (!Connected || command == null || string.IsNullOrEmpty(command.id) || pendingCommand != null ||
                command.action == "gallery_cancel") return;
            pendingCommand = new StudioPendingCommand
            {
                id = command.id,
                action = command.action,
                started_ticks = DateTime.UtcNow.Ticks,
                ready = false,
                console = new string[0]
            };
            CommandLogs.Clear();
            SavePendingCommand();
            if (command.action == "read_selected_number")
            {
                try { CompletePending(true, ReadSelectedNumber(command.number_field), new string[0]); }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                return;
            }
            if (command.action == "inspect_renderers")
            {
                try { CompletePending(true, StudioRendererInspector.Inspect(command.renderer_query), new string[0]); }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                return;
            }
            if (command.action == "inspect_references")
            {
                try { CompletePending(true, StudioSceneReferences.Inspect(), new string[0]); }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                return;
            }
            if (command.action == "level_catalog" || command.action == "level_build")
            {
                try
                {
                    string result = command.action == "level_catalog" ? StudioLevelBuilder.Catalog() : StudioLevelBuilder.Build(command.level_request);
                    bool success = command.action == "level_catalog" || JsonUtility.FromJson<StudioLevelReport>(result).success;
                    CompletePending(success, result, new string[0]);
                }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                return;
            }
            if (command.action == "build_windows64")
            {
                BuildWindowsPlayer(command);
                return;
            }
            if (command.action == "console")
            {
                pendingCommand.success = true;
                pendingCommand.message = Logs.Count == 0 ? "Console пуста: новых сообщений нет" : "Console прочитана";
                pendingCommand.console = Logs.ToArray();
                pendingCommand.ready = true;
                SavePendingCommand();
                return;
            }
            if (command.action == "play_start")
            {
                Logs.Clear();
                if (EditorApplication.isPlaying)
                {
                    pendingCommand.success = true;
                    pendingCommand.message = "Unity уже находится в Play Mode";
                    pendingCommand.ready = true;
                    SavePendingCommand();
                }
                else EditorApplication.isPlaying = true;
                return;
            }
            if (command.action == "play_stop")
            {
                if (!EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    pendingCommand.success = true;
                    pendingCommand.message = "Play Mode уже остановлен";
                    pendingCommand.console = Logs.ToArray();
                    pendingCommand.ready = true;
                    SavePendingCommand();
                }
                else EditorApplication.isPlaying = false;
                return;
            }
            if (command.action == "tests_edit")
            {
                string error = StartEditModeTests();
                if (!string.IsNullOrEmpty(error)) CompleteExternalCommand(false, error, new string[0]);
                return;
            }
            if (command.action == "gallery_verify")
            {
                try { InvokeGallery("BeginStudioVerification", command.id, command.gallery_request); }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
                return;
            }
            if (command.action == "compile")
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    pendingCommand.success = false;
                    pendingCommand.message = "Останови Play Mode перед компиляцией";
                    pendingCommand.ready = true;
                    SavePendingCommand();
                    return;
                }
                try
                {
                    AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                    CompilationPipeline.RequestScriptCompilation();
                }
                catch (Exception e)
                {
                    pendingCommand.success = false;
                    pendingCommand.message = "Не удалось запросить компиляцию: " + e.Message;
                    pendingCommand.ready = true;
                    SavePendingCommand();
                }
                return;
            }
            pendingCommand.success = false;
            pendingCommand.message = "Команда не разрешена мостом Unity: " + command.action;
            pendingCommand.ready = true;
            SavePendingCommand();
        }

        static string[] EnabledBuildScenes()
        {
            var scenes = new List<string>();
            foreach (var scene in EditorBuildSettings.scenes)
                if (scene.enabled) scenes.Add(scene.path);
            return scenes.ToArray();
        }

        static void BuildWindowsPlayer(StudioUnityCommand command)
        {
            try
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || BuildPipeline.isBuildingPlayer)
                    throw new InvalidOperationException("Unity занята: выйди из Play Mode и дождись компиляции.");
                if (EditorUserBuildSettings.activeBuildTarget != BuildTarget.StandaloneWindows64)
                    throw new InvalidOperationException("Выбери Windows x64 в Unity Build Settings. Студия не меняет платформу автоматически.");
                if (PlayerSettings.GetScriptingBackend(BuildTargetGroup.Standalone) != ScriptingImplementation.Mono2x)
                    throw new InvalidOperationException("Первый профиль поддерживает Mono. IL2CPP требует отдельного профиля.");
                for (int i = 0; i < SceneManager.sceneCount; i++)
                    if (SceneManager.GetSceneAt(i).isDirty) throw new InvalidOperationException("Сначала сохрани изменённые сцены Unity.");
                if (command.build_scenes == null || command.build_scenes.Length == 0 || command.build_scenes.Length > 20)
                    throw new InvalidOperationException("В сборке должны быть сохранённые сцены.");
                var project = Directory.GetParent(Application.dataPath).FullName;
                foreach (string scene in command.build_scenes)
                {
                    if (!scene.StartsWith("Assets/", StringComparison.Ordinal) || scene.Contains("..") || scene.Contains("\\") ||
                        !scene.EndsWith(".unity", StringComparison.Ordinal) || !File.Exists(Path.Combine(project, scene)))
                        throw new InvalidOperationException("Недопустимая сцена сборки.");
                }
                string root = Path.GetFullPath(@"D:\AI\studio\builds") + Path.DirectorySeparatorChar;
                string output = Path.GetFullPath(command.build_output ?? "");
                if (!output.StartsWith(root, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(output) != "Game.exe")
                    throw new InvalidOperationException("Сборка разрешена только в новой папке Студии.");
                string folder = Path.GetDirectoryName(output);
                for (var dir = new DirectoryInfo(folder); dir != null && dir.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase); dir = dir.Parent)
                    if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("Ссылки в папке сборки запрещены.");
                if (Directory.Exists(folder)) throw new InvalidOperationException("Папка player уже существует; перезапись запрещена.");
                var options = new BuildPlayerOptions { scenes = command.build_scenes, locationPathName = output,
                    target = BuildTarget.StandaloneWindows64, options = command.development ? BuildOptions.Development : BuildOptions.None };
                var report = BuildPipeline.BuildPlayer(options);
                pendingCommand.build_result = report.summary.result.ToString();
                pendingCommand.build_output = output;
                pendingCommand.success = report.summary.result == BuildResult.Succeeded;
                pendingCommand.message = "Windows x64: " + report.summary.result + "; ошибок: " + report.summary.totalErrors + "; байт: " + report.summary.totalSize;
            }
            catch (Exception error)
            {
                pendingCommand.success = false;
                pendingCommand.message = error.Message;
            }
            pendingCommand.console = CommandLogs.ToArray();
            pendingCommand.ready = true;
            SavePendingCommand();
        }

        static void UpdatePendingCommand()
        {
            if (!pendingCommand.ready && pendingCommand.action == "compile")
            {
                var elapsed = new TimeSpan(DateTime.UtcNow.Ticks - pendingCommand.started_ticks).TotalSeconds;
                if (elapsed >= 2.0 && !EditorApplication.isCompiling && !EditorApplication.isUpdating)
                {
                    bool hasErrors = CommandLogs.Exists(item => item.StartsWith("Error:", StringComparison.OrdinalIgnoreCase));
                    pendingCommand.success = !hasErrors;
                    pendingCommand.message = hasErrors
                        ? "Компиляция завершилась с ошибками"
                        : "Компиляция Unity завершена без ошибок";
                    pendingCommand.console = CommandLogs.ToArray();
                    pendingCommand.ready = true;
                    SavePendingCommand();
                }
            }
            if (!pendingCommand.ready && pendingCommand.action == "play_start" && EditorApplication.isPlaying)
            {
                pendingCommand.success = true;
                pendingCommand.message = "Unity вошла в Play Mode";
                pendingCommand.console = Logs.ToArray();
                pendingCommand.ready = true;
                SavePendingCommand();
            }
            if (!pendingCommand.ready && pendingCommand.action == "play_stop" &&
                !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                pendingCommand.success = true;
                pendingCommand.message = "Play Mode остановлен";
                pendingCommand.console = Logs.ToArray();
                pendingCommand.ready = true;
                SavePendingCommand();
            }
            if (!pendingCommand.ready && pendingCommand.action == "tests_edit")
            {
                var elapsed = new TimeSpan(DateTime.UtcNow.Ticks - pendingCommand.started_ticks).TotalSeconds;
                if (elapsed >= 900.0)
                    CompleteExternalCommand(false, "EditMode-тесты не завершились за 15 минут", Logs.ToArray());
            }
            if (!pendingCommand.ready && pendingCommand.action == "gallery_verify")
            {
                try
                {
                    var result = InvokeGallery("PollStudioVerification", pendingCommand.id) as string[];
                    if (result != null && result.Length == 2)
                    {
                        pendingCommand.cancelled = result[0] == "cancelled";
                        CompletePending(result[0] == "passed", result[1], new string[0]);
                    }
                    else if (DateTime.UtcNow.Ticks - pendingCommand.started_ticks >= TimeSpan.FromSeconds(185).Ticks)
                        CompletePending(false, "Unity не завершила проверку галереи вовремя.", new string[0]);
                }
                catch (Exception e) { CompletePending(false, e.GetBaseException().Message, new string[0]); }
            }
            if (pendingCommand.ready && !resultInFlight &&
                EditorApplication.timeSinceStartup >= nextResultAttempt) PostPendingResult();
        }

        static string StartEditModeTests()
        {
            try
            {
                Type bridgeType = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    bridgeType = assembly.GetType("LocalStudio.Chat.StudioChatTestsBridge", false);
                    if (bridgeType != null) break;
                }
                if (bridgeType == null)
                    return "Unity Test Framework не установлен в проекте. Добавь пакет com.unity.test-framework и обнови плагин Студии.";
                var method = bridgeType.GetMethod("RunEditMode", System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.Static);
                if (method == null) return "Модуль EditMode-тестов установлен некорректно";
                return method.Invoke(null, null) as string ?? "";
            }
            catch (Exception e) { return "Не удалось запустить EditMode-тесты: " + e.GetBaseException().Message; }
        }

        internal static void CompleteExternalCommand(bool success, string message, string[] output)
        {
            if (pendingCommand == null || pendingCommand.action != "tests_edit") return;
            CompletePending(success, message, output);
        }

        static object InvokeGallery(string name, params object[] args)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType("DIVER.EditorTools.LockGalleryGenerator", false);
                var method = type?.GetMethod(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                if (method != null) return method.Invoke(null, args);
            }
            throw new InvalidOperationException("В подключённом проекте нет адаптера галереи DIVER.");
        }

        static void CompletePending(bool success, string message, string[] output)
        {
            pendingCommand.success = success;
            pendingCommand.message = message;
            pendingCommand.console = output ?? new string[0];
            pendingCommand.ready = true;
            SavePendingCommand();
        }

        static void PostPendingResult()
        {
            resultInFlight = true;
            var result = new StudioUnityCommandResult
            {
                id = pendingCommand.id,
                session_id = SessionId,
                success = pendingCommand.success,
                cancelled = pendingCommand.cancelled,
                build_result = pendingCommand.build_result,
                build_output = pendingCommand.build_output,
                message = pendingCommand.message,
                console = pendingCommand.console ?? new string[0]
            };
            try
            {
                var client = new WebClient();
                client.Headers[HttpRequestHeader.ContentType] = "application/json";
                client.UploadStringCompleted += (sender, args) =>
                {
                    resultInFlight = false;
                    if (args.Error == null)
                    {
                        LastError = "";
                        ClearPendingCommand();
                    }
                    else
                    {
                        var webError = args.Error as WebException;
                        var response = webError != null ? webError.Response as HttpWebResponse : null;
                        if (response != null && response.StatusCode == HttpStatusCode.Conflict)
                        {
                            // The server was restarted and deliberately forgot its in-flight queue.
                            ClearPendingCommand();
                        }
                        else
                        {
                            LastError = "Не удалось вернуть результат команды в Студию: " + args.Error.Message;
                            nextResultAttempt = EditorApplication.timeSinceStartup + 2.0;
                        }
                    }
                    client.Dispose();
                    EditorApplication.delayCall += Repaint;
                };
                client.UploadStringAsync(new Uri(BaseUrl + "/api/unity/live/commands/result"), "POST",
                    JsonUtility.ToJson(result));
            }
            catch (Exception e)
            {
                resultInFlight = false;
                LastError = e.Message;
            }
        }

        static void SavePendingCommand()
        {
            if (pendingCommand == null) return;
            EditorPrefs.SetString(ProjectPreference("PendingCommand"), JsonUtility.ToJson(pendingCommand));
            EditorPrefs.SetString(ProjectPreference("PendingLogs"),
                JsonUtility.ToJson(new StudioStringList { items = CommandLogs.ToArray() }));
        }

        static void LoadPendingCommand()
        {
            string raw = EditorPrefs.GetString(ProjectPreference("PendingCommand"), "");
            if (!string.IsNullOrEmpty(raw)) pendingCommand = JsonUtility.FromJson<StudioPendingCommand>(raw);
            if (pendingCommand != null && string.IsNullOrEmpty(pendingCommand.id)) ClearPendingCommand();
            if (pendingCommand != null && pendingCommand.action == "build_windows64" && !pendingCommand.ready)
            {
                pendingCommand.ready = true;
                pendingCommand.success = false;
                pendingCommand.message = "Перезагрузка редактора прервала сборку. Результат не подтверждён.";
            }
            string logs = EditorPrefs.GetString(ProjectPreference("PendingLogs"), "");
            if (!string.IsNullOrEmpty(logs))
            {
                var saved = JsonUtility.FromJson<StudioStringList>(logs);
                if (saved != null && saved.items != null) CommandLogs.AddRange(saved.items);
            }
        }

        static void ClearPendingCommand()
        {
            pendingCommand = null;
            CommandLogs.Clear();
            EditorPrefs.DeleteKey(ProjectPreference("PendingCommand"));
            EditorPrefs.DeleteKey(ProjectPreference("PendingLogs"));
            nextCommandPoll = EditorApplication.timeSinceStartup + 0.5;
        }

        static void Post(string route, string json, bool connectionRequest = false)
        {
            try
            {
                var client = new WebClient();
                client.Headers[HttpRequestHeader.ContentType] = "application/json";
                client.UploadStringCompleted += (sender, args) =>
                {
                    if (args.Error != null)
                    {
                        var webError = args.Error as WebException;
                        var response = webError != null ? webError.Response as HttpWebResponse : null;
                        if (response != null && response.StatusCode == HttpStatusCode.Conflict)
                        {
                            LastError = "Связь отключена в Студии. Нажмите «Подключить», когда она снова понадобится.";
                            Connected = false;
                            SaveReconnect(false);
                        }
                        else
                        {
                            LastError = "Студия недоступна: " + args.Error.Message;
                            if (connectionRequest) Connected = false;
                        }
                    }
                    else LastError = "";
                    client.Dispose();
                    EditorApplication.delayCall += Repaint;
                };
                client.UploadStringAsync(new Uri(BaseUrl + route), "POST", json);
            }
            catch (Exception e) { LastError = e.Message; Connected = false; Repaint(); }
        }

        static void Repaint()
        {
            foreach (var window in Resources.FindObjectsOfTypeAll<StudioChatWindow>()) window.Repaint();
        }
    }

    internal class StudioChatWindow : EditorWindow
    {
        internal static void Open()
        {
            var window = GetWindow<StudioChatWindow>();
            window.titleContent = new GUIContent("Студия");
            window.minSize = new Vector2(330, 230);
            window.Show();
        }

        void OnGUI()
        {
            EditorGUILayout.Space(10);
            GUILayout.Label("Связь с локальным чатом", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Передаёт в Студию сцену, выбранный объект, связанные C#-скрипты и Console. После подтверждения плана умеет компилировать, запускать и останавливать Play Mode, а при установленном Test Framework — выполнять EditMode-тесты. Произвольные команды ОС не выполняются.", MessageType.Info);
            EditorGUILayout.Space(6);
            var scene = SceneManager.GetActiveScene();
            EditorGUILayout.LabelField("Проект", System.IO.Path.GetFileName(System.IO.Directory.GetParent(Application.dataPath).FullName));
            EditorGUILayout.LabelField("Сцена", scene.IsValid() ? scene.name : "—");
            EditorGUILayout.LabelField("Выбрано", Selection.activeObject != null ? Selection.activeObject.name : "ничего");
            EditorGUILayout.Space(8);
            var old = GUI.backgroundColor;
            if (StudioChatBridge.Connected)
            {
                GUI.backgroundColor = new Color(0.75f, 0.45f, 0.25f);
                if (GUILayout.Button("Отключить от Студии", GUILayout.Height(36))) StudioChatBridge.Disconnect();
                GUI.backgroundColor = old;
                EditorGUILayout.HelpBox("Подключено. Контекст обновляется автоматически; подтверждённые команды компиляции, Console, Play Mode и EditMode-тестов принимаются из Студии.", MessageType.None);
                if (GUILayout.Button("Обновить контекст сейчас")) StudioChatBridge.SendSnapshot();
            }
            else
            {
                GUI.backgroundColor = new Color(0.35f, 0.65f, 0.45f);
                if (GUILayout.Button("Подключить к Студии", GUILayout.Height(36))) StudioChatBridge.Connect();
                GUI.backgroundColor = old;
            }
            if (!string.IsNullOrEmpty(StudioChatBridge.LastError)) EditorGUILayout.HelpBox(StudioChatBridge.LastError, MessageType.Error);
            EditorGUILayout.Space(5);
            if (GUILayout.Button("Открыть чат Студии")) Application.OpenURL("http://127.0.0.1:7860/?tab=chat");
        }
    }
}
