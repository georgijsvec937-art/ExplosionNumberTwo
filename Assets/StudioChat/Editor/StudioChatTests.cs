using System;
using System.Collections.Generic;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace LocalStudio.Chat
{
    // Installed only when the target project already contains com.unity.test-framework.
    internal static class StudioChatTestsBridge
    {
        static TestRunnerApi api;
        static StudioCallbacks callbacks;

        public static string RunEditMode()
        {
            if (api != null) return "Unity Test Framework уже выполняет тесты";
            try
            {
                api = ScriptableObject.CreateInstance<TestRunnerApi>();
                callbacks = new StudioCallbacks();
                api.RegisterCallbacks(callbacks);
                api.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode }));
                return "";
            }
            catch (Exception e)
            {
                Cleanup();
                return "Не удалось запустить EditMode-тесты: " + e.GetBaseException().Message;
            }
        }

        static void Cleanup()
        {
            if (api != null && callbacks != null)
            {
                try { api.UnregisterCallbacks(callbacks); }
                catch { }
            }
            if (api != null) UnityEngine.Object.DestroyImmediate(api);
            api = null;
            callbacks = null;
        }

        sealed class StudioCallbacks : ICallbacks
        {
            const int MaxResultLines = 40;
            readonly List<string> lines = new List<string>();
            readonly List<string> failures = new List<string>();

            public void RunStarted(ITestAdaptor testsToRun) { }
            public void TestStarted(ITestAdaptor test) { }

            public void TestFinished(ITestResultAdaptor result)
            {
                if (result == null || result.Test == null || result.Test.IsSuite) return;
                bool failed = result.TestStatus.ToString() == "Failed";
                var destination = failed ? failures : lines;
                if (failed && destination.Count >= MaxResultLines) return;
                string line = result.TestStatus + ": " + result.FullName + " (" + result.Duration.ToString("F3") + "s)";
                if (!string.IsNullOrEmpty(result.Message)) line += " — " + result.Message.Replace('\n', ' ');
                if (destination.Count == MaxResultLines) destination.RemoveAt(0);
                destination.Add(line);
            }

            public void RunFinished(ITestResultAdaptor result)
            {
                int passed = result != null ? result.PassCount : 0;
                int failed = result != null ? result.FailCount : 0;
                int skipped = result != null ? result.SkipCount : 0;
                int inconclusive = result != null ? result.InconclusiveCount : 0;
                int total = passed + failed + skipped + inconclusive;
                bool success = result != null && total > 0 && failed == 0;
                string message = total == 0
                    ? "Unity Test Framework не нашёл EditMode-тестов"
                    : "EditMode-тесты: " + passed + " пройдено, " + failed + " ошибок, " + skipped + " пропущено, " + inconclusive + " без вывода";
                // Studio displays the tail of the command output. Keep passing tests from hiding failures.
                string[] output = (failures.Count > 0 ? failures : lines).ToArray();
                Cleanup();
                StudioChatBridge.CompleteExternalCommand(success, message, output);
            }
        }
    }
}
