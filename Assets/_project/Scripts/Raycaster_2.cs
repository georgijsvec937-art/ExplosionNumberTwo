using System;
using UnityEngine;

public class Raycaster_2 : MonoBehaviour
{
    [SerializeField] private Camera _camera;
    [SerializeField] private InputReader_2 _reader;

    public event Action<Cube_2> CubeClicked;

    private void OnEnable()
    {
        _reader.Clicked += OnClicked;
    }

    private void OnDisable()
    {
        _reader.Clicked -= OnClicked;
    }

    private void OnClicked()
    {
        Ray ray = _camera.ScreenPointToRay(Input.mousePosition);

        if (Physics.Raycast(ray, out RaycastHit hitInfo)
            && hitInfo.collider.TryGetComponent(out Cube_2 cube2))
        {
            CubeClicked?.Invoke(cube2);
        }
    }
}
