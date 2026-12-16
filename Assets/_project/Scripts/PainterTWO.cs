using UnityEngine;

public class PainterTWO : MonoBehaviour
{
    public void Paint(Cube_2 cube_2)
    {
        cube_2.Renderer.material.color = UnityEngine.Random.ColorHSV();
    }
}
