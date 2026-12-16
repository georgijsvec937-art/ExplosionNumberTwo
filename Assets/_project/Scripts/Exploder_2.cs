using UnityEngine;

public class Exploder_2 : MonoBehaviour
{
    [SerializeField] private float _force = 5f;
    [SerializeField] private float _radius = 5f;
    [SerializeField] private ParticleSystem _particleSystem;
    [SerializeField] private AudioSource _audioSource;
    [SerializeField] private float _minPitch = 0.25f; 
    [SerializeField] private float _maxPitch = 0.8f; 

    public void Explode(Cube_2 cube_2, Vector3 position)
    {
        cube_2.Rigidbody.AddExplosionForce(_force, position, _radius);
    }

    public void Explode(Cube_2 cube)
    {
        float updateForce = _force / cube.Scale.x;
        float updateRadius = _radius / cube.Scale.x;

        Collider[] colliders = Physics.OverlapSphere(cube.transform.position, updateRadius);

        for (int i = 0; i < colliders.Length; i++)
        {
            if (colliders[i].attachedRigidbody != null)
                colliders[i].GetComponent<Rigidbody>().AddExplosionForce(updateForce, cube.transform.position, updateRadius);
        }

        ParticleSystem explosionVFX = Instantiate(_particleSystem, cube.transform.position, Quaternion.identity);
        explosionVFX.transform.localScale /= cube.Scale.x;

        _audioSource.pitch = Random.Range(_minPitch, _maxPitch);
        _audioSource.transform.position = cube.transform.position;
        _audioSource.Play();
    }
}
