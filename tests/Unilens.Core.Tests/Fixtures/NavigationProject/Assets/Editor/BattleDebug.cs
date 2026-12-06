using Nav.Battle;
using Nav.Shared;
using UnityEditor;
using UnityEngine;

namespace Nav.EditorTools
{
    public class BattleDebug : Editor
    {
        public override void OnInspectorGUI()
        {
            BattleLoop loop = (BattleLoop)target;
            loop.RunTurn();
            Debug.Log(Linked.Twice(loop.Score));
        }
    }
}
