using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Pult
{
    internal sealed class TaskPair : IDisposable
    {
        private const string ServerField = "server";
        private const string PairField = "pair";
        private const string SignKeyField = "sign_key";
        private const string AgreeKeyField = "agree_key";
        private const string PcSignField = "pc_sign";
        private const string PcAgreeField = "pc_agree";

        public readonly string Server;
        public readonly string Id;
        public readonly PairKeys Keys;
        public readonly DirectionKeys Directions;
        private readonly string pcSign;
        private readonly string pcAgree;
        private readonly string transcript;

        private TaskPair(string server, string id, PairKeys keys, string pcSign, string pcAgree)
        {
            Server = server;
            Id = id;
            Keys = keys;
            this.pcSign = pcSign;
            this.pcAgree = pcAgree;
            transcript = PairCrypto.Transcript(id, pcSign, pcAgree, keys.SignPublic, keys.AgreePublic);
            Directions = PairCrypto.DeriveKeys(keys.Agree, P256.ParsePoint(pcAgree), transcript);
        }

        public static string FilePath
        {
            get { return UserDataPaths.File("task-pair.json"); }
        }

        public static TaskPair Load()
        {
            Dictionary<string, object> saved = StateFiles.Read(FilePath);
            string server = Json.String(saved, ServerField);
            string id = Json.String(saved, PairField);
            string pcSign = Json.String(saved, PcSignField);
            string pcAgree = Json.String(saved, PcAgreeField);
            if (string.IsNullOrEmpty(server) || !StrictJson.IsIdentifier(id) || P256.ParsePoint(pcSign) == null || P256.ParsePoint(pcAgree) == null) return null;
            try
            {
                PairKeys keys = PairKeys.Open(Json.String(saved, SignKeyField), Json.String(saved, AgreeKeyField));
                return keys == null ? null : new TaskPair(server, id, keys, pcSign, pcAgree);
            }
            catch (CryptographicException error)
            {
                AppLog.Append("task client: keys not opened: " + error.Message);
                return null;
            }
        }

        public static TaskPair Create(Dictionary<string, object> offer)
        {
            string server = Json.String(offer, "s");
            string id = Json.String(offer, "c");
            string pcSign = Json.String(offer, "ps");
            string pcAgree = Json.String(offer, "pa");
            if (AppSettings.ServerProblem(server ?? "") != null || string.IsNullOrEmpty(server) || !StrictJson.IsIdentifier(id) || Base64Url.Decode(Json.String(offer, "k"), PairCrypto.SecretLength) == null
                || P256.ParsePoint(pcSign) == null || P256.ParsePoint(pcAgree) == null)
            {
                throw PathProblem.Closed("Pult made a pairing offer that is not understood");
            }
            Forget();
            TaskPair pair;
            try
            {
                pair = new TaskPair(server, id, PairKeys.Create(), pcSign, pcAgree);
            }
            catch (CryptographicException error)
            {
                throw PathProblem.Closed("the keys are not created: " + error.Message);
            }
            if (StateFiles.Write(FilePath, pair.Saved())) return pair;
            pair.Keys.Delete();
            pair.Dispose();
            throw PathProblem.Closed("the pair is not saved in the data folder of Pult");
        }

        public static void Forget()
        {
            Dictionary<string, object> saved = StateFiles.Read(FilePath);
            PairKeys.DeleteByName(Json.String(saved, SignKeyField));
            PairKeys.DeleteByName(Json.String(saved, AgreeKeyField));
            PairRecord.Delete(FilePath);
        }

        public string Claim(string secret)
        {
            return Json.Write(new Dictionary<string, object>
            {
                { "phone_sign", Keys.SignPublic },
                { "phone_agree", Keys.AgreePublic },
                { "tag", Base64Url.Encode(PairCrypto.ClaimTag(Base64Url.Decode(secret), transcript)) }
            });
        }

        public void Dispose()
        {
            Keys.Dispose();
        }

        private Dictionary<string, object> Saved()
        {
            return new Dictionary<string, object>
            {
                { ServerField, Server },
                { PairField, Id },
                { SignKeyField, Keys.SignName },
                { AgreeKeyField, Keys.AgreeName },
                { PcSignField, pcSign },
                { PcAgreeField, pcAgree }
            };
        }
    }
}
