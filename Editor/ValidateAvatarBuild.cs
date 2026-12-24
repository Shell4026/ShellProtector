#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

namespace Shell.Protector
{
    public sealed class BeginBuildValidation : IVRCSDKPreprocessAvatarCallback
    {
        // Capture the tester before editor-only components are stripped and before NDMF starts.
        public int callbackOrder => -12000;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            return ValidateAvatarBuild.Run(avatarGameObject, true);
        }
    }

    public sealed class ValidateAvatarBuild : IVRCSDKPreprocessAvatarCallback
    {
        public int callbackOrder => int.MaxValue;

        public bool OnPreprocessAvatar(GameObject avatarGameObject)
        {
            return Run(avatarGameObject, false);
        }

        internal static bool Run(GameObject avatar, bool begin)
        {
            string message;
            try
            {
                if (begin)
                {
                    BuildValidation.Begin(avatar);
                    return true;
                }
                message = BuildValidation.Finish(avatar, out string warning);
                if (warning != null) Debug.LogWarning(warning, avatar);
                if (message == null) return true;
            }
            catch (Exception ex)
            {
                string language = avatar.GetComponentInChildren<ShellProtector>(true)?.Language ??
                    avatar.GetComponentInChildren<ShellProtectorTester>(true)?.Language ?? "eng";
                Debug.LogWarning("[ShellProtector] " + LanguageManager.GetInstance().GetLang(language,
                    "Could not complete decryption checks.") + "\n" + ex, avatar);
                return true;
            }

            Debug.LogError(message, avatar);
            if (!Application.isBatchMode && !EditorApplication.isPlayingOrWillChangePlaymode)
                EditorApplication.delayCall += () => ValidationErrorWindow.ShowError(message);
            return false;
        }
    }

    internal sealed class ValidationErrorWindow : EditorWindow
    {
        string message;
        Vector2 scroll;

        public static void ShowError(string error)
        {
            var window = GetWindow<ValidationErrorWindow>(true, "ShellProtector", true);
            window.message = error;
            window.minSize = new Vector2(460, 200);
            window.scroll = Vector2.zero;
            window.Repaint();
        }

        void OnGUI()
        {
            scroll = EditorGUILayout.BeginScrollView(scroll);
            EditorGUILayout.HelpBox(message, MessageType.Error);
            EditorGUILayout.EndScrollView();
        }
    }
}
#endif
