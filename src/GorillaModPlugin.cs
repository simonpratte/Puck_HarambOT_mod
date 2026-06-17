using System;
using UnityEngine;

namespace GorillaMod
{
    // Puck loads plugins through IPuckPlugin (bool OnEnable() / bool OnDisable()).
    // We spawn a single DontDestroyOnLoad GameObject that hosts the gorilla logic, exactly
    // like the Final10Countdown mod does for its countdown behaviour.
    public class GorillaModPlugin : IPuckPlugin
    {
        private static GameObject modGameObject;

        public bool OnEnable()
        {
            try
            {
                modGameObject = new GameObject("GorillaMod");
                modGameObject.AddComponent<GorillaBehaviour>();
                UnityEngine.Object.DontDestroyOnLoad(modGameObject);
                Debug.Log("[GorillaMod] Enabled");
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogError("[GorillaMod] Failed to enable: " + exception);
                return false;
            }
        }

        public bool OnDisable()
        {
            try
            {
                if (modGameObject != null)
                {
                    UnityEngine.Object.Destroy(modGameObject);
                    modGameObject = null;
                }
                Debug.Log("[GorillaMod] Disabled");
                return true;
            }
            catch (Exception exception)
            {
                Debug.LogError("[GorillaMod] Failed to disable: " + exception);
                return false;
            }
        }
    }
}
