using System;
using System.Collections.Generic;
using Example.Tools;
using Game.Core;
using ThirdParty;
using UnityEngine;

namespace Game
{
    /// <summary>The player's tank.</summary>
    [RequireComponent(typeof(Collider))]
    public class Player : MonoBehaviour, IDamageable
    {
        private const int MaxHealth = 100;

        public static int Instances;

        [SerializeField] private int health = MaxHealth;
        [SerializeField] private WeaponConfig weapon;
        [SerializeReference] private IAbility ability;
        public float speed = 5f;
        public List<Stats> history = new List<Stats>();
        [NonSerialized] public int cachedValue;
        public readonly int Frozen = 1;
        private int score;

        public event Action<int> Damaged;

        [field: SerializeField] public string DisplayName { get; private set; }

        public int Health => health;

        public int Score => score;

        private void Awake()
        {
            Instances++;
            ThirdPartyLog.Write("Player awake");
        }

        private void Update()
        {
            score += MathTools.Clamp(1, 0, 10);
        }

        private void OnTriggerEnter(Collider other)
        {
            TakeDamage(DamageMath.Scale(weapon.damage, 2));
        }

        /// <summary>Takes damage from an unknown source.</summary>
        public void TakeDamage(int amount)
        {
            health = Mathf.Max(0, health - amount);
            Damaged?.Invoke(amount);
        }

        public void TakeDamage(int amount, string source)
        {
            Debug.Log(source);
            TakeDamage(amount);
        }

        public void Heal(int amount)
        {
            health = Mathf.Min(MaxHealth, health + amount);
        }

        public void UseAbility()
        {
            ability?.Use(this);
        }
    }
}