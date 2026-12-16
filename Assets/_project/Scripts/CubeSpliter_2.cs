using System.Collections.Generic;
using UnityEngine;

public class CubeSpliter_2 : MonoBehaviour
{
    private const int MinRandomNumber = 2;
    private const int MaxRandomNumber = 6;

    [SerializeField] private Cube_2 _prefabCube;

    public List<Cube_2> Split(Cube_2 cube_2)
    {
        List<Cube_2> result = new List<Cube_2>();

        int randomCountCubes = UnityEngine.Random.Range(MinRandomNumber, MaxRandomNumber + 1);
        int divider = 2;

        for (int i = 0; i < randomCountCubes; i++)
        {
            Vector3 spawnPosition = UnityEngine.Random.insideUnitSphere;
            spawnPosition.y = 0;
            spawnPosition += cube_2.transform.position;

            Cube_2 child = Instantiate(_prefabCube, spawnPosition, Quaternion.identity);
            child.Initialize(cube_2.ChanceSplit / divider);

            result.Add(child);
        }

        return result;
    }
}
