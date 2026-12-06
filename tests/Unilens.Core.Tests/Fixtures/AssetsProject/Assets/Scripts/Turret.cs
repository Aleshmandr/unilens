using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Serialization;

namespace Game
{
    [Serializable]
    public class Ammo
    {
        public int damage;
        public float speed;
    }

    public class Turret : MonoBehaviour
    {
        [FormerlySerializedAs("rotationSpeed")] public float turnSpeed;
        public Ammo ammo;
        [SerializeField] private List<Ammo> spareAmmo = new List<Ammo>();
        public UnityEvent onFire = new UnityEvent();
        private int shots;

        public int Spare => spareAmmo.Count;

        public void Fire()
        {
            shots++;
            onFire.Invoke();
        }
    }
}
