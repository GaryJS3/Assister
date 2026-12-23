using Assister.Voice;
using Google.Protobuf;
using Onnx;

internal static class WakeTraining
{
    private const int Width = WakeEmbeddingExtractor.PooledSize;

    public static void Train(string Models, string Corpus, string Destination)
    {
        using var Extractor = new WakeEmbeddingExtractor(Models, 4);
        var Examples = new List<(float[] X, bool Positive)>();
        foreach (var FileName in Directory.GetFiles(Path.Combine(Corpus, "train"), "*.pcm").Order(StringComparer.Ordinal))
        {
            var Label = Path.GetFileName(FileName).Split('-')[0];
            if (Label is not ("yes" or "no")) throw new InvalidDataException("Missing training label.");
            var Audio = File.ReadAllBytes(FileName);
            OnnxWakeVerifier.Validate(Audio, default);
            foreach (var Version in new[] { Audio, WakeCorpus.Resample(Audio, 0.92, 2560, 0.8),
                WakeCorpus.Resample(Audio, 1.08, 6400, 0.55), WakeCorpus.Resample(Audio, 1, 9600, 1.1) })
                Examples.Add((Extractor.ExtractPooled(Version), Label == "yes"));
        }
        var Positives = Examples.Count(E => E.Positive);
        var Negatives = Examples.Count - Positives;
        if (Positives == 0 || Negatives == 0) throw new InvalidDataException("Both labels are required.");
        Console.WriteLine($"Training on {Positives} positive and {Negatives} negative windows.");
        var Means = new double[Width];
        var Scales = new double[Width];
        for (var I = 0; I < Width; I++)
        {
            Means[I] = Examples.Average(E => (double)E.X[I]);
            Scales[I] = Math.Sqrt(Examples.Average(E => Math.Pow(E.X[I] - Means[I], 2)) + 1e-6);
            foreach (var (X, _) in Examples) X[I] = (float)((X[I] - Means[I]) / Scales[I]);
        }
        // Class-balanced logistic regression, full batch, L2 penalty excluding the intercept.
        var Weights = new double[Width];
        var Gradient = new double[Width];
        double Bias = 0;
        for (var Epoch = 0; Epoch < 500; Epoch++)
        {
            Array.Clear(Gradient);
            double BiasGradient = 0;
            foreach (var (X, Positive) in Examples)
            {
                var Logit = Bias;
                for (var I = 0; I < Width; I++) Logit += Weights[I] * X[I];
                var Error = (1 / (1 + Math.Exp(-Logit)) - (Positive ? 1 : 0)) / (2 * (Positive ? Positives : Negatives));
                BiasGradient += Error;
                for (var I = 0; I < Width; I++) Gradient[I] += Error * X[I];
            }
            Bias -= 0.05 * BiasGradient;
            for (var I = 0; I < Width; I++) Weights[I] -= 0.05 * (Gradient[I] + 0.01 * Weights[I]);
        }
        // Fold normalization into the model, so the server only supplies raw pooled features.
        for (var I = 0; I < Width; I++)
        {
            Weights[I] /= Scales[I];
            Bias -= Means[I] * Weights[I];
        }
        var Parameters = Weights.Select(W => (float)W).ToArray();
        if (!double.IsFinite(Bias) || Parameters.Any(W => !float.IsFinite(W))) throw new InvalidDataException();
        var Bytes = Export(Parameters, (float)Bias);
        using var Session = new Microsoft.ML.OnnxRuntime.InferenceSession(Bytes);
        using var Input = Microsoft.ML.OnnxRuntime.OrtValue.CreateTensorValueFromMemory(Means.Select(M => (float)M).ToArray(), [1, Width]);
        using var Run = new Microsoft.ML.OnnxRuntime.RunOptions();
        using var Output = Session.Run(Run, Session.InputNames, new[] { Input }, Session.OutputNames);
        var Predicted = Output.Single().GetTensorDataAsSpan<float>()[0];
        var Expected = 1 / (1 + Math.Exp(-(Bias + Weights.Zip(Means, (W, M) => W * M).Sum())));
        if (!float.IsFinite(Predicted) || Math.Abs(Predicted - Expected) > 0.0001)
            throw new InvalidDataException("ONNX export did not reproduce the fitted model.");
        File.WriteAllBytes(Destination, Bytes);
    }

    private static byte[] Export(float[] Weights, float Bias)
    {
        const int Float = (int)TensorProto.Types.DataType.Float;
        static ValueInfoProto Matrix(string Name, int Columns) => new()
        {
            Name = Name,
            Type = new TypeProto { TensorType = new TypeProto.Types.Tensor
            {
                ElemType = Float,
                Shape = new TensorShapeProto { Dim = { new TensorShapeProto.Types.Dimension { DimValue = 1 },
                    new TensorShapeProto.Types.Dimension { DimValue = Columns } } }
            } }
        };
        var Model = new ModelProto
        {
            IrVersion = 8, ProducerName = "Assister", OpsetImport = { new OperatorSetIdProto { Version = 13 } },
            Graph = new GraphProto
            {
                Name = "hey-jarvis-pooled-v1", Input = { Matrix("features", Width) }, Output = { Matrix("score", 1) },
                Initializer =
                {
                    new TensorProto { Name = "weights", DataType = Float, Dims = { Width, 1 }, FloatData = { Weights } },
                    new TensorProto { Name = "bias", DataType = Float, Dims = { 1 }, FloatData = { Bias } }
                },
                Node =
                {
                    new NodeProto { OpType = "Gemm", Input = { "features", "weights", "bias" }, Output = { "logit" } },
                    new NodeProto { OpType = "Sigmoid", Input = { "logit" }, Output = { "score" } }
                }
            }
        };
        return Model.ToByteArray();
    }
}
