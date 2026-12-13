#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

#if MODULAR
using nadena.dev.modular_avatar.core;
#endif

namespace Shell.Protector
{
    public static class KeyBroadcastMenu
    {
        public const string InstallerObjectName = "ShellProtectorMenu";
        public const string RootControlName = "ShellProtector";
        public const string BroadcastControlName = "Key Broadcast";
        public const string BurstControlName = "Sync Once";

        public static VRCExpressionsMenu CreateMenuAsset(UserKey key, OutputPaths paths, AssetWriter writer, bool saveAsAsset)
        {
            var subMenu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            subMenu.name = "ShellProtector_BroadcastSubMenu";
            subMenu.controls = new List<VRCExpressionsMenu.Control>
            {
                new VRCExpressionsMenu.Control
                {
                    name = BroadcastControlName,
                    type = VRCExpressionsMenu.Control.ControlType.Toggle,
                    parameter = new VRCExpressionsMenu.Control.Parameter { name = ParameterManager.GetBroadcastKeyName(key) },
                    value = 1f
                },
                new VRCExpressionsMenu.Control
                {
                    name = BurstControlName,
                    type = VRCExpressionsMenu.Control.ControlType.Toggle,
                    parameter = new VRCExpressionsMenu.Control.Parameter { name = ParameterManager.GetBurstKeyName(key) },
                    value = 1f
                }
            };

            var rootMenu = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
            rootMenu.name = "ShellProtector_BroadcastMenu";
            rootMenu.controls = new List<VRCExpressionsMenu.Control>
            {
                new VRCExpressionsMenu.Control
                {
                    name = RootControlName,
                    type = VRCExpressionsMenu.Control.ControlType.SubMenu,
                    subMenu = subMenu
                }
            };

            if (saveAsAsset && paths != null && writer != null && paths.Folders != null)
            {
                writer.CreateAssetInFolder(subMenu, paths.Folders.AvatarGuid, paths.MenuName(subMenu.name));
                writer.CreateAssetInFolder(rootMenu, paths.Folders.AvatarGuid, paths.MenuName(rootMenu.name));
            }

            return rootMenu;
        }

        // Uses MA Menu Installer when Modular Avatar is present; falls back to appending to the descriptor's menu directly.
        public static VRCExpressionsMenu Install(GameObject avatar, UserKey key, OutputPaths paths, AssetWriter writer, bool saveAsAsset, bool useModularAvatar)
        {
            if (avatar == null || key == null)
                return null;

            VRCExpressionsMenu menu = CreateMenuAsset(key, paths, writer, saveAsAsset);

#if MODULAR
            if (useModularAvatar)
            {
                AttachModularAvatarInstaller(avatar, menu);
                return menu;
            }
#endif
            AppendToDescriptorMenu(avatar, menu, paths, writer, saveAsAsset);
            return menu;
        }

#if MODULAR
        public static ModularAvatarMenuInstaller AttachModularAvatarInstaller(GameObject avatar, VRCExpressionsMenu menu)
        {
            Transform existing = avatar.transform.Find(InstallerObjectName);
            GameObject holder = existing != null ? existing.gameObject : new GameObject(InstallerObjectName);
            if (existing == null)
                holder.transform.SetParent(avatar.transform, false);

            var installer = holder.GetComponent<ModularAvatarMenuInstaller>();
            if (installer == null)
                installer = holder.AddComponent<ModularAvatarMenuInstaller>();
            installer.menuToAppend = menu;
            return installer;
        }
#endif

        static void AppendToDescriptorMenu(GameObject avatar, VRCExpressionsMenu rootMenu, OutputPaths paths, AssetWriter writer, bool saveAsAsset)
        {
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor == null)
                return;

            VRCExpressionsMenu target;
            if (descriptor.expressionsMenu != null)
            {
                target = Object.Instantiate(descriptor.expressionsMenu);
                target.name = descriptor.expressionsMenu.name + "_encrypted";
            }
            else
            {
                target = ScriptableObject.CreateInstance<VRCExpressionsMenu>();
                target.name = avatar.name + "_Menu_encrypted";
            }

            if (target.controls == null)
                target.controls = new List<VRCExpressionsMenu.Control>();

            if (target.controls.Count < VRCExpressionsMenu.MAX_CONTROLS)
                target.controls.Add(rootMenu.controls[0]);
            else
                Debug.LogWarning("[ShellProtector] The avatar's Expressions Menu is full (8 controls); couldn't append the ShellProtector menu.");

            if (saveAsAsset && paths != null && writer != null && paths.Folders != null)
                writer.CreateAssetInFolder(target, paths.Folders.AvatarGuid, paths.MenuName(target.name));

            descriptor.expressionsMenu = target;
            EditorUtility.SetDirty(descriptor);
        }
    }
}
#endif
