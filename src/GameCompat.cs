// GameCompat.cs - Access to game managers and shims for APIs the game no longer exposes

using UnityEngine;

public static class GameCompat
{
    private static GameManager gameManager;
    private static ChatManager chatManager;
    private static ServerManager serverManager;
    private static GameModeManager gameModeManager;
    private static VoteManager voteManager;

    // The manager singletons no longer expose a public Instance, so look them up in the scene and cache them.
    public static GameManager GameManager => Resolve(ref gameManager);
    public static ChatManager ChatManager => Resolve(ref chatManager);
    public static ServerManager ServerManager => Resolve(ref serverManager);
    public static GameModeManager GameModeManager => Resolve(ref gameModeManager);
    public static VoteManager VoteManager => Resolve(ref voteManager);

    private static T Resolve<T>(ref T cached) where T : Object
    {
        if (cached == null) cached = Object.FindAnyObjectByType<T>();
        return cached;
    }

    // Puck.Server_Freeze / Server_Unfreeze were removed; the game still derives Puck.IsFrozen from the constraints.
    public static void FreezePuck(Puck puck)
    {
        if (puck != null && puck.Rigidbody != null)
            puck.Rigidbody.constraints = RigidbodyConstraints.FreezeAll;
    }

    public static void UnfreezePuck(Puck puck)
    {
        if (puck != null && puck.Rigidbody != null)
            puck.Rigidbody.constraints = RigidbodyConstraints.None;
    }

    // PlayerBody.Server_Teleport and Stick.Server_Teleport were removed; move the body and its stick directly.
    public static void TeleportPlayerBody(PlayerBody body, Vector3 position, Quaternion rotation)
    {
        if (body == null) return;

        Vector3 stickOffset = Vector3.zero;
        Quaternion stickRotation = Quaternion.identity;
        var stick = body.Stick;
        if (stick != null && stick.Rigidbody != null)
        {
            // Keep the stick where it is relative to the body
            stickOffset = Quaternion.Inverse(body.transform.rotation) * (stick.Rigidbody.position - body.transform.position);
            stickRotation = Quaternion.Inverse(body.transform.rotation) * stick.Rigidbody.rotation;
        }

        body.transform.SetPositionAndRotation(position, rotation);
        if (body.Rigidbody != null)
        {
            body.Rigidbody.position = position;
            body.Rigidbody.rotation = rotation;
            body.Rigidbody.linearVelocity = Vector3.zero;
            body.Rigidbody.angularVelocity = Vector3.zero;
        }

        if (stick != null && stick.Rigidbody != null)
        {
            stick.Rigidbody.position = position + rotation * stickOffset;
            stick.Rigidbody.rotation = rotation * stickRotation;
            stick.Rigidbody.linearVelocity = Vector3.zero;
            stick.Rigidbody.angularVelocity = Vector3.zero;
        }
    }
}
