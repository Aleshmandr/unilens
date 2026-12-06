using System;
using System.Collections.Generic;
using UnityEngine;

namespace Game
{
    public interface IItem
    {
    }

    [Serializable]
    public class Potion : IItem
    {
        public int heal;
    }

    public class Inventory : ScriptableObject
    {
        [SerializeReference] public List<IItem> items = new List<IItem>();
        public GameObject tank;
        public MonoBehaviour icon;
    }
}
