using UnityEngine;

public class Cube_2 : MonoBehaviour
{
    private float _chanceSplit = 1.0f;

    public float ChanceSplit => _chanceSplit;
    public Vector3 Scale => transform.localScale;
    public Rigidbody Rigidbody { get; private set; }
    public Renderer Renderer { get; private set; }

    private void Awake()
    {
        Rigidbody = GetComponent<Rigidbody>();
        Renderer = GetComponent<Renderer>();
    }

    public void Initialize(float chanceSplite)
    {
        _chanceSplit = chanceSplite;

        transform.localScale = new Vector3(chanceSplite, chanceSplite, chanceSplite);
    }
}
