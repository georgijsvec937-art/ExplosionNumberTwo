using System.Collections.Generic;
using UnityEngine;

public class ControllSystem: MonoBehaviour
{
    [SerializeField] private Raycaster_2 _raycaster;
    [SerializeField] private CubeSpliter_2 _cubeSpliter;
    [SerializeField] private Exploder_2 _exploder;
    [SerializeField] private PainterTWO _painter;

    private void OnEnable()
    {
        _raycaster.CubeClicked += OnCubeClicked;
    }

    private void OnDisable()
    {
        _raycaster.CubeClicked -= OnCubeClicked;
    }

    private void OnCubeClicked(Cube_2 cube)
    {
        float randomChance = UnityEngine.Random.value;
        Vector3 position = cube.transform.position;

        if (cube.ChanceSplit > randomChance)
        {
            List<Cube_2> childrens = _cubeSpliter.Split(cube);
            Destroy(cube.gameObject);

            for (int i = 0; i < childrens.Count; i++)
            {
                _painter.Paint(childrens[i]);
                _exploder.Explode(childrens[i], position);
            }
        }
        else
        {
            _exploder.Explode(cube);
            Destroy(cube.gameObject);
        }
    }
}