using LiteCMS.Search;
using Microsoft.Extensions.AI;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace LiteCMS.Search.Vector;

/// <summary>
/// Local sentence embeddings with ONNX Runtime: BERT word-piece tokens → model → CLS pooling → L2 normalisation.
/// Default model: BAAI/bge-small-en-v1.5 (384 dimensions). No API key, nothing leaves the machine.
/// Run scripts/download-model.sh to fetch model.onnx and vocab.txt.
/// </summary>
public sealed class OnnxEmbedder : IEmbedder, IDisposable
{
    private const int MaxTokens = 512;
    private readonly InferenceSession _session;
    private readonly BertTokenizer _tokenizer;
    private readonly string _queryInstruction;
    private readonly bool _hasTokenTypes;
    private readonly SemaphoreSlim _gate = new(Environment.ProcessorCount > 2 ? 2 : 1);

    public string ModelId { get; }
    public int Dimensions { get; } = 384;

    /// <param name="queryInstruction">bge models expect this prefix on queries (not on passages).</param>
    public OnnxEmbedder(string modelPath, string vocabPath, string modelId = "bge-small-en-v1.5",
        string queryInstruction = "Represent this sentence for searching relevant passages: ")
    {
        var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        _session = new InferenceSession(modelPath, options);
        _tokenizer = BertTokenizer.Create(vocabPath, new BertOptions { LowerCaseBeforeTokenization = true });
        _hasTokenTypes = _session.InputMetadata.ContainsKey("token_type_ids");
        _queryInstruction = queryInstruction;
        ModelId = modelId;
    }

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbedPurpose purpose, CancellationToken ct = default)
    {
        if (texts.Count == 0) return [];
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                var result = new float[texts.Count][];
                for (var start = 0; start < texts.Count; start += 16)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = texts.Skip(start).Take(16).Select(t => purpose == EmbedPurpose.Query ? _queryInstruction + t : t).ToList();
                    var vectors = Run(batch);
                    for (var i = 0; i < vectors.Length; i++) result[start + i] = vectors[i];
                }
                return result;
            }, ct);
        }
        finally { _gate.Release(); }
    }

    private float[][] Run(IReadOnlyList<string> texts)
    {
        var encoded = texts.Select(Encode).ToList();
        var len = encoded.Max(e => e.Length);
        var n = encoded.Count;
        var ids = new long[n * len];
        var mask = new long[n * len];
        for (var b = 0; b < n; b++)
            for (var t = 0; t < encoded[b].Length; t++)
            {
                ids[b * len + t] = encoded[b][t];
                mask[b * len + t] = 1;
            }
        var shape = new[] { n, len };
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(ids, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, shape)),
        };
        if (_hasTokenTypes) inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[n * len], shape)));

        using var outputs = _session.Run(inputs);
        var tensor = outputs.First().AsTensor<float>();
        var dims = tensor.Dimensions.ToArray();
        var result = new float[n][];
        for (var b = 0; b < n; b++)
        {
            var v = new float[Dimensions];
            for (var d = 0; d < Dimensions; d++)
                v[d] = dims.Length == 3 ? tensor[b, 0, d] : tensor[b, d]; // [batch, seq, dim] → CLS token; or pooled [batch, dim]
            result[b] = Normalize(v);
        }
        return result;
    }

    private int[] Encode(string text)
    {
        var ids = _tokenizer.EncodeToIds(text, addSpecialTokens: true);
        if (ids.Count <= MaxTokens) return ids.ToArray();
        var cut = ids.Take(MaxTokens - 1).ToList();
        cut.Add(ids[^1]); // keep [SEP]
        return cut.ToArray();
    }

    private static float[] Normalize(float[] v)
    {
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    public void Dispose()
    {
        _session.Dispose();
        _gate.Dispose();
    }
}

/// <summary>Uses any Microsoft.Extensions.AI embedding generator (e.g. a cloud model) as the LiteCMS embedder.</summary>
public sealed class GeneratorEmbedder(IEmbeddingGenerator<string, Embedding<float>> generator, string modelId, int dimensions,
    string? queryInstruction = null) : IEmbedder
{
    public string ModelId { get; } = modelId;
    public int Dimensions { get; } = dimensions;

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbedPurpose purpose, CancellationToken ct = default)
    {
        var input = purpose == EmbedPurpose.Query && queryInstruction is not null ? texts.Select(t => queryInstruction + t) : texts;
        var result = await generator.GenerateAsync(input, null, ct);
        return result.Select(e =>
        {
            var v = e.Vector.ToArray();
            if (v.Length != Dimensions) throw new InvalidOperationException($"Embedding model returned {v.Length} dimensions; the index expects {Dimensions}.");
            return v;
        }).ToArray();
    }
}
