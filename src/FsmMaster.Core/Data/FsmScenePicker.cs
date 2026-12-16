// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Generic;
using UnityEngine;

namespace FsmMaster;

// Resolves "which FSM-owning object is under the cursor" for the graph overlay's pick mode - the
// gesture that lets an FSM be opened by clicking the thing it drives on screen instead of hunting for
// its name in the Open dropdown's scene/object lists.
//
// Only objects that already own at least one live PlayMakerFSM are candidates: this exists to reach an
// FSM, so an object with none of them is nothing to offer. That also keeps the candidate list bounded by
// the snapshot's own FSM count (hundreds) rather than by the room's GameObject count (thousands), which
// is what makes a per-event projection pass affordable while the pointer is being moved around.
//
// An object's on-screen extent is taken from its renderers and 2D colliders rather than from a physics
// raycast: a raycast only reports colliders on layers the query is set up for and only where a collider
// actually exists, while a good half of the FSMs worth clicking on drive something drawn but not
// collidable (and the reverse - an invisible trigger volume - is worth reaching too). Bounds also cost
// nothing to read, so the whole candidate list can be re-projected every event, which it has to be:
// enemies move, and so does the camera.
//
// Three rules keep an object's clickable area to what it actually looks like, because the obvious
// implementation (union every renderer and collider in the subtree into one box) makes almost everything
// in these games screen-sized and so picks near-arbitrary objects:
//  - Each renderer/collider is hit-tested as its own rect, and an object's rank is the area of the
//    SMALLEST of its parts containing the pointer - never the union. An enemy with a distant trailing
//    effect is otherwise ranked by a box spanning both.
//  - The subtree walk stops at any descendant that owns a PlayMakerFSM of its own. That descendant is
//    separately clickable, so letting it also count towards its parent's extent means the parent wins
//    clicks aimed at the child.
//  - Colliders are only consulted when the object draws nothing at all. Enemies here routinely carry
//    room-sized alert/attack-range triggers; those are ranges, not the shape you aim at. An object with
//    no renderer (a plain trigger volume) has nothing else to offer, so there they're all it uses.
internal static class FsmScenePicker
{
    // One FSM-owning GameObject, with the components its on-screen parts are derived from resolved once
    // at collect time. The arrays are gathered including inactive children, so an object that turns part
    // of itself on mid-pick doesn't need the list rebuilt - PickAt skips whatever isn't drawing instead.
    internal sealed class Candidate
    {
        public int InstanceId;
        public string Label = "";
        public GameObject? Root;

        // This object's FSMs: parallel lists of the name to offer in the pick menu and the index back
        // into the snapshot the pick was collected from, which is what actually opens a tab. Carried on
        // the candidate rather than looked up again after the click, so the menu lists exactly the FSMs
        // the highlighted object had when it was collected.
        public List<int> FsmIndices = new();
        public List<string> FsmNames = new();

        public int FsmCount => FsmIndices.Count;
        public Renderer[] Renderers = ArrayPolyfill.Empty<Renderer>();
        public Collider2D[] Colliders = ArrayPolyfill.Empty<Collider2D>();

        // The part that was under the pointer on the last PickAt, in IMGUI's convention (top-left origin,
        // y down) - what the overlay outlines, so what's drawn is exactly what the hit test matched
        // rather than a bounding box over parts the pointer isn't near.
        public Rect HitRect;

        // That part's area, which is what ranks this candidate against everything else under the pointer.
        public float HitArea;
    }

    // The FSM-owning objects in this snapshot, one entry per distinct GameObject. Called once when pick
    // mode is entered, not per event: the component walk allocates, and an object's hierarchy doesn't
    // change often enough to be worth re-walking at frame rate.
    public static List<Candidate> Collect(FsmSnapshot snapshot)
    {
        var byInstanceId = new Dictionary<int, Candidate>(snapshot.Fsms.Count);
        var ordered = new List<Candidate>(snapshot.Fsms.Count);

        // Every object that owns an FSM, resolved before any subtree is walked - the walk needs to
        // recognise a nested FSM owner as it descends, which it can't do one candidate at a time.
        var fsmOwnerIds = new HashSet<int>();
        foreach (FsmIdentityInfo fsm in snapshot.Fsms)
        {
            // Same guard FsmDrilldownHierarchy.Build carries: a snapshot can outlive some of the
            // components in it (Unity fake-null), and reaching .gameObject on one of those throws.
            // Prefab templates are skipped throughout this class: nothing outside a loaded scene is
            // drawn on screen, so projecting one can only cost time and produce a candidate that can
            // never be aimed at.
            if (fsm.Component != null && !fsm.IsPrefab)
            {
                fsmOwnerIds.Add(fsm.Component.gameObject.GetInstanceID());
            }
        }

        var renderers = new List<Renderer>(8);
        var colliders = new List<Collider2D>(8);

        for (int i = 0; i < snapshot.Fsms.Count; i++)
        {
            FsmIdentityInfo fsm = snapshot.Fsms[i];
            if (fsm.Component == null || fsm.IsPrefab)
            {
                continue;
            }

            GameObject gameObject = fsm.Component.gameObject;
            int instanceId = gameObject.GetInstanceID();
            if (!byInstanceId.TryGetValue(instanceId, out Candidate? candidate))
            {
                renderers.Clear();
                colliders.Clear();
                CollectParts(gameObject.transform, instanceId, fsmOwnerIds, renderers, colliders);

                candidate = new Candidate
                {
                    InstanceId = instanceId,
                    Label = fsm.GameObjectName,
                    Root = gameObject,
                    Renderers = renderers.ToArray(),
                    Colliders = colliders.ToArray(),
                };

                byInstanceId[instanceId] = candidate;
                ordered.Add(candidate);
            }

            candidate.FsmIndices.Add(i);
            candidate.FsmNames.Add(fsm.FsmName);
        }

        return ordered;
    }

    // Every candidate with a part under guiPoint, that part's area ascending - so the enemy standing in
    // front of a backdrop wins over the backdrop, and the pick mode's own scroll-to-cycle still reaches
    // whatever is behind it.
    public static void PickAt(List<Candidate> candidates, Camera camera, Vector2 guiPoint, List<Candidate> into)
    {
        into.Clear();

        foreach (Candidate candidate in candidates)
        {
            if (candidate.Root == null || !candidate.Root.activeInHierarchy)
            {
                continue;
            }

            bool hit = false;
            bool drawsAnything = false;

            foreach (Renderer renderer in candidate.Renderers)
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                {
                    continue;
                }

                drawsAnything = true;
                TestPart(candidate, renderer.bounds, camera, guiPoint, ref hit);
            }

            // Colliders are the fallback for an object that draws nothing of its own - see this class's
            // own header for why they aren't simply unioned in alongside the renderers.
            if (!drawsAnything)
            {
                foreach (Collider2D collider in candidate.Colliders)
                {
                    if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy)
                    {
                        continue;
                    }

                    TestPart(candidate, collider.bounds, camera, guiPoint, ref hit);
                }
            }

            if (hit)
            {
                into.Add(candidate);
            }
        }

        into.Sort((a, b) => a.HitArea.CompareTo(b.HitArea));
    }

    // The camera the pick is projected through. Camera.main is the normal answer in both games; the
    // fallback covers the frames around a scene transition where the main camera has been destroyed and
    // its replacement hasn't been tagged yet, which is exactly when a snapshot refresh is also in flight.
    public static Camera? ResolveCamera()
    {
        Camera? camera = Camera.main;
        if (camera != null)
        {
            return camera;
        }

        return Camera.current != null ? Camera.current : null;
    }

    // Keeps the smallest part containing the pointer, which is what the candidate is ranked and outlined
    // by. Parts not containing it are ignored outright rather than widening anything.
    private static void TestPart(Candidate candidate, Bounds worldBounds, Camera camera, Vector2 guiPoint, ref bool hit)
    {
        if (!TryProjectBounds(worldBounds, camera, out Rect rect) || !rect.Contains(guiPoint))
        {
            return;
        }

        float area = rect.width * rect.height;
        if (hit && area >= candidate.HitArea)
        {
            return;
        }

        candidate.HitRect = rect;
        candidate.HitArea = area;
        hit = true;
    }

    // The object's own renderers/colliders plus those of every descendant down to (but not including) any
    // that owns a PlayMakerFSM of its own - see this class's header for why that boundary exists.
    // Inactive children are gathered too; whether they're currently drawing is decided per event in PickAt.
    private static void CollectParts(Transform transform, int ownerInstanceId, HashSet<int> fsmOwnerIds, List<Renderer> renderers, List<Collider2D> colliders)
    {
        int instanceId = transform.gameObject.GetInstanceID();
        if (instanceId != ownerInstanceId && fsmOwnerIds.Contains(instanceId))
        {
            return;
        }

        renderers.AddRange(transform.GetComponents<Renderer>());
        colliders.AddRange(transform.GetComponents<Collider2D>());

        for (int i = 0; i < transform.childCount; i++)
        {
            CollectParts(transform.GetChild(i), ownerInstanceId, fsmOwnerIds, renderers, colliders);
        }
    }

    // Projects an axis-aligned world box onto the screen as the axis-aligned box that contains all eight
    // of its projected corners, converted from Unity's bottom-left screen origin to IMGUI's top-left one.
    // All eight rather than the four facing ones because neither game guarantees an orthographic camera
    // to this code, and a perspective projection spreads the far corners wider than the near ones.
    private static bool TryProjectBounds(Bounds worldBounds, Camera camera, out Rect screenRect)
    {
        screenRect = default;

        Vector3 min = worldBounds.min;
        Vector3 max = worldBounds.max;

        float left = float.MaxValue;
        float right = float.MinValue;
        float bottom = float.MaxValue;
        float top = float.MinValue;
        bool anyInFront = false;

        for (int corner = 0; corner < 8; corner++)
        {
            var world = new Vector3(
                (corner & 1) == 0 ? min.x : max.x,
                (corner & 2) == 0 ? min.y : max.y,
                (corner & 4) == 0 ? min.z : max.z);

            Vector3 screen = camera.WorldToScreenPoint(world);

            // A corner behind the camera projects to a mirrored, meaningless point - dropped rather than
            // folded into the extent, so an object straddling the camera plane still reports the part of
            // itself that's actually in front.
            if (screen.z <= 0f)
            {
                continue;
            }

            anyInFront = true;
            left = Mathf.Min(left, screen.x);
            right = Mathf.Max(right, screen.x);
            bottom = Mathf.Min(bottom, screen.y);
            top = Mathf.Max(top, screen.y);
        }

        if (!anyInFront)
        {
            return false;
        }

        // Unity screen space is bottom-left origin; IMGUI (and every rect this overlay works in) is
        // top-left. The box's own top edge is therefore derived from the largest y, not the smallest.
        screenRect = new Rect(left, Screen.height - top, Mathf.Max(0f, right - left), Mathf.Max(0f, top - bottom));
        return true;
    }
}
