using System.Collections.Generic;
using Nav.Shared;
using Nav.Tools;
using Nav.Units;
using UnityEngine;

namespace Nav.Battle
{
    public class BattleLoop : MonoBehaviour
    {
        [SerializeField] private BattleConfig config;
        private readonly List<Unit> units = new List<Unit>();
        private int turn;
        public int Score;

        private void Start()
        {
            RunTurn();
        }

        public void RunTurn()
        {
            turn++;
            foreach (Unit unit in units)
            {
                unit.Damaged += OnDamaged;
                Advance(unit);
                unit.Fire();
            }

            Score += Geometry.Clamp(turn, 0, config.turns);
            Count(out turn);
            Swap(ref Score);
            Score = Linked.Twice(Score);
        }

        public void Stop()
        {
            foreach (Unit unit in units)
            {
                unit.Damaged -= OnDamaged;
            }
        }

        private void Advance(IMovable movable)
        {
            movable.Move(movable.Speed);
        }

        private void OnDamaged(int damage)
        {
            Score -= damage;
        }

        private static void Count(out int value)
        {
            value = 0;
        }

        private static void Swap(ref int value)
        {
            value = -value;
        }
    }
}
