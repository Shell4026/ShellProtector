#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;

#if MODULAR_AVATAR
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
        // installTarget null means the root Expressions Menu.
        public static VRCExpressionsMenu Install(GameObject avatar, UserKey key, OutputPaths paths, AssetWriter writer, bool saveAsAsset, bool useModularAvatar,
            VRCExpressionsMenu installTarget = null)
        {
            if (avatar == null || key == null)
                return null;

            VRCExpressionsMenu menu = CreateMenuAsset(key, paths, writer, saveAsAsset);

#if MODULAR_AVATAR
            if (useModularAvatar)
            {
                AttachModularAvatarInstaller(avatar, menu, key, installTarget);
                return menu;
            }
#endif
            if (installTarget != null)
                Debug.LogWarning("[ShellProtector] Installing the broadcast menu into a chosen submenu requires Modular Avatar; it was added to the root Expressions Menu instead.");
            AppendToDescriptorMenu(avatar, menu, paths, writer, saveAsAsset);
            return menu;
        }

        // Whether MA will find target in the avatar's menu tree: the descriptor's menu or a menu another MA installer appends.
        public static bool IsMenuInAvatar(GameObject avatar, VRCExpressionsMenu target)
        {
            if (avatar == null || target == null)
                return false;
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor != null && ContainsMenu(descriptor.expressionsMenu, target))
                return true;
#if MODULAR_AVATAR
            foreach (ModularAvatarMenuInstaller installer in avatar.GetComponentsInChildren<ModularAvatarMenuInstaller>(true))
            {
                if (installer.gameObject.name != InstallerObjectName && ContainsMenu(installer.menuToAppend, target))
                    return true;
            }
#endif
            return false;
        }

        public static bool ContainsMenu(VRCExpressionsMenu root, VRCExpressionsMenu target)
        {
            if (root == null || target == null)
                return false;
            var visited = new HashSet<VRCExpressionsMenu>();
            var pending = new Stack<VRCExpressionsMenu>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                VRCExpressionsMenu menu = pending.Pop();
                if (menu == null || !visited.Add(menu))
                    continue;
                if (menu == target)
                    return true;
                if (menu.controls == null)
                    continue;
                foreach (VRCExpressionsMenu.Control control in menu.controls)
                {
                    if (control != null && control.type == VRCExpressionsMenu.Control.ControlType.SubMenu && control.subMenu != null)
                        pending.Push(control.subMenu);
                }
            }
            return false;
        }

#if MODULAR_AVATAR
        public static ModularAvatarMenuInstaller AttachModularAvatarInstaller(GameObject avatar, VRCExpressionsMenu menu, UserKey key = null,
            VRCExpressionsMenu installTarget = null)
        {
            Transform existing = avatar.transform.Find(InstallerObjectName);
            GameObject holder = existing != null ? existing.gameObject : new GameObject(InstallerObjectName);
            if (existing == null)
                holder.transform.SetParent(avatar.transform, false);

            var installer = holder.GetComponent<ModularAvatarMenuInstaller>();
            if (installer == null)
                installer = holder.AddComponent<ModularAvatarMenuInstaller>();
            installer.menuToAppend = menu;
            // MA finds the target by reference while walking the avatar's menu tree, so a menu that is neither under the
            // descriptor's menu nor installed by another MA installer silently installs nothing.
            installer.installTargetMenu = installTarget;

            // Register the local menu parameters with MA so FixupExpressionsMenuPass does not strip them
            // before ShellProtector's Transforming pass adds key parameters.
            if (key != null)
            {
                var maParams = holder.GetComponent<ModularAvatarParameters>();
                if (maParams == null)
                    maParams = holder.AddComponent<ModularAvatarParameters>();
                if (maParams.parameters == null)
                    maParams.parameters = new List<ParameterConfig>();
                // Saved, or every avatar load would broadcast the key again until the wearer turns it off.
                AddModularAvatarParameter(maParams.parameters, ParameterManager.GetBroadcastKeyName(key), 1f, saved: true);
                AddModularAvatarParameter(maParams.parameters, ParameterManager.GetBurstKeyName(key), 0f, saved: false);
            }

            return installer;
        }

        static void AddModularAvatarParameter(List<ParameterConfig> parameters, string name, float defaultValue, bool saved)
        {
            if (parameters.Any(p => p.nameOrPrefix == name))
                return;
            parameters.Add(new ParameterConfig
            {
                nameOrPrefix = name,
                remapTo = "",
                internalParameter = false,
                isPrefix = false,
                syncType = ParameterSyncType.Bool,
                localOnly = true,
                saved = saved,
                defaultValue = defaultValue
            });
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
