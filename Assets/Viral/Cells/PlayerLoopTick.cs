using System;
using System.Collections.Generic;
using UnityEngine.LowLevel;

/// <summary>
/// A system's one static tick a frame in the player loop's Update (instead of an Update() per object: ~1000 script
/// calls a frame for a few bits of work). Call Install from OnEnable while the system's static "installed" flag is
/// false: a script reload drops the loop's managed delegates, skips [RuntimeInitializeOnLoadMethod]s and brings that
/// flag back false, so the first OnEnable after it puts the tick back.
/// </summary>
public static class PlayerLoopTick
{
    public static void Install(Type owner, PlayerLoopSystem.UpdateFunction tick)
    {
        PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
        for (int i = 0; i < loop.subSystemList.Length; i++)
        {
            if (loop.subSystemList[i].type != typeof(UnityEngine.PlayerLoop.Update)) continue;
            var list = new List<PlayerLoopSystem>(loop.subSystemList[i].subSystemList);
            list.RemoveAll(s => s.type != null && s.type.FullName == owner.FullName); // an earlier play's / domain's
            list.Add(new PlayerLoopSystem { type = owner, updateDelegate = tick });
            loop.subSystemList[i].subSystemList = list.ToArray();
            PlayerLoop.SetPlayerLoop(loop);
            return;
        }
    }
}
