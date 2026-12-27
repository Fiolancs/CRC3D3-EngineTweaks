using System;
using System.Collections;
using System.Collections.Generic;
using CRC3D_RenderOptimize.Common;
using CrcMove;
using CrcMove.Event;
using HarmonyLib;
using Script;

namespace CRC3D_RenderOptimize.Loading;

/// <summary>
/// After the game has created its map, it sets up over a hundred places one after another. It waits a frame for each, and in each for
/// one character at a time to load, all behind a black screen. This runs the same code of the game, but prepares all
/// places in one frame, so that all characters load at the same time. What needs them comes after that, in the game's order.
/// </summary>
internal static class MapSetup
{
    private static Type createCharacter, setUpEvents;
    private static bool preparing;
    private static BGDataSerializer place;

    public static void Install(Feature owner)
    {
        createCharacter = Coroutine(typeof(MoveNPCManager), nameof(MoveNPCManager.Create));
        setUpEvents = Coroutine(typeof(MoveEventManager), nameof(MoveEventManager.Setup));
        // First, so that Profiling measures all of it.
        owner.Harmony.Patch(Require.Method(typeof(MoveBGManager), "NewSetupBG"), postfix: new HarmonyMethod(typeof(MapSetup), nameof(Steer)) { priority = Priority.First });
        owner.Harmony.Patch(Require.Method(typeof(BGDataSerializer), nameof(BGDataSerializer.LoadSetupScript)), prefix: new HarmonyMethod(typeof(MapSetup), nameof(HoldBackScript)));

        static Type Coroutine(Type type, string name) => AccessTools.EnumeratorMoveNext(Require.Method(type, name)).DeclaringType;
    }

    // ---- The patches ----

    // The method only creates the coroutine, which runs afterwards.
    private static void Steer(MoveBGManager __instance, ref IEnumerator __result) => __result = Run(__result, __instance);

    // The game asks for the script of each place just before it sets up the place's events.
    private static bool HoldBackScript(BGDataSerializer __instance)
    {
        if (preparing)
            place = __instance;
        return !preparing;
    }

    // ---- The new order ----

    private static IEnumerator Run(IEnumerator game, MoveBGManager manager)
    {
        List<IEnumerator> characters = [];
        List<(BGDataSerializer Place, IEnumerator Events)> places = [];
        BGDataSerializer last = null;
        // Where the game waits for a frame we go on at once, except in Finish.
        while (Prepare(game))
        {
            if (last == null)
                last = LastPlace(manager);
            if (game.Current is not IEnumerator step)
            {
                if (game.Current != null)
                    throw new InvalidOperationException($"The map setup waits for something new: {game.Current}");
            }
            else if (step.GetType() == createCharacter)
            {
                // Up to where it waits for the character to load.
                if (step.MoveNext())
                    characters.Add(step);
            }
            else if (step.GetType() == setUpEvents)
            {
                places.Add((place, step));
                // Only then the game goes on to what it does for the whole map, which has to come last.
                if (place == last)
                    yield return Finish(characters, places);
            }
            else
            {
                throw new InvalidOperationException($"The map setup has a new step: {step.GetType()}");
            }
        }
        if (place != last)
            throw new InvalidOperationException("The last place of the map was not the last that the game set up");
        place = null;
    }

    // The game has the same list. Elevators that it creates come with a place too, but never as the last one.
    private static BGDataSerializer LastPlace(MoveBGManager manager) => manager.FieldRootObject.GetComponentsInChildren<BGDataSerializer>(true)[^1];

    private static bool Prepare(IEnumerator game)
    {
        preparing = true;
        try
        {
            return game.MoveNext();
        }
        finally
        {
            preparing = false;
        }
    }

    private static IEnumerator Finish(List<IEnumerator> characters, List<(BGDataSerializer Place, IEnumerator Events)> places)
    {
        foreach (IEnumerator character in characters)
        {
            while (character.MoveNext())
                yield return character.Current;
        }
        // The claw machines and the photo booth of the game see now that their place is there, and need to be in it before its events.
        yield return null;
        foreach ((BGDataSerializer place, IEnumerator events) in places)
        {
            // As the game does it.
            BaseKagManager script = place.LoadSetupScript();
            if (script != null)
            {
                while (script.enabled && (script.kag.IsExecScenario() || script.isExecWaitEnabled))
                    yield return null;
                script.enabled = false;
            }
            RunAtOnce(events);
        }
    }

    private static void RunAtOnce(IEnumerator coroutine)
    {
        while (coroutine.MoveNext())
        {
            if (coroutine.Current is IEnumerator inner)
                RunAtOnce(inner);
        }
    }
}
