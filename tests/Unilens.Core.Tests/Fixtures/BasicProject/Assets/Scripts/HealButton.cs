using UnityEngine;
using UnityEngine.Events;

namespace Game
{
    public class HealButton : MonoBehaviour
    {
        public UnityEvent onClick = new UnityEvent();

        public void Click()
        {
            onClick.Invoke();
        }
    }
}