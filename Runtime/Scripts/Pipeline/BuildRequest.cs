#if UNITY_EDITOR
using UnityEngine;

namespace Shell.Protector
{
    public sealed class BuildRequest
    {
        public BuildRequest(GameObject avatar, bool clone, ShellProtector owner = null, bool deferObfuscation = false, bool menuInstalled = false)
        {
            Avatar = avatar;
            Clone = clone;
            Owner = owner;
            DeferObfuscation = deferObfuscation;
            MenuInstalled = menuInstalled;
        }

        public GameObject Avatar { get; }
        // Encrypt a copy and disable the original (manual encryption). Otherwise the avatar itself is encrypted (NDMF upload).
        public bool Clone { get; }
        // What the ShellProtectorTester of a copy points to, so it can set the user key in the editor.
        public ShellProtector Owner { get; }
        // Leave the blendshapes as they are: the NDMF build obfuscates them later (Pipeline.RunDeferredPass).
        public bool DeferObfuscation { get; }
        // True when the NDMF Generating pass already attached the broadcast menu installer before Modular Avatar ran.
        public bool MenuInstalled { get; }
    }
}
#endif
